using System.Collections.Concurrent;
using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Dlna;
using DLNACast.Core.Localization;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Storage;

namespace DLNACast.Core.Engine;

/// <summary>
/// Default headless implementation of <see cref="ICastEngine"/>. Contains zero WinUI or
/// DispatcherQueue dependencies so it can be driven by any UI, CLI, service, or test harness.
/// </summary>
public sealed class CastEngine : ICastEngine
{
    private readonly IAudioSourceCatalog _audioCatalog;
    private readonly IRendererDiscovery _discovery;
    private readonly Func<CastCoordinator> _coordinatorFactory;
    private readonly Func<MiPlaySystemAudioTransmitter> _miPlayTransmitterFactory;
    private readonly ILocalOutputManager _localOutputs;
    private readonly IRendererController _controller;
    private readonly bool _ownsDiscovery;
    private readonly bool _ownsController;
    private readonly bool _usesLegacySharedMiPlaySession;
    private readonly Func<string?> _defaultPhysicalOutputEndpointIdProvider;

    private readonly Lock _sessionGate = new();
    private readonly SemaphoreSlim _groupGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _targetStartGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DlnaSessionHandle> _dlnaSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MiPlaySessionHandle> _miPlaySessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LocalSpeakerSessionHandle> _localSpeakerSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _recoveringMiPlayMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingMiPlayRejoin> _pendingMiPlayRejoins = new(StringComparer.OrdinalIgnoreCase);

    private MiPlaySharedAudioSession? _activeMiPlaySharedSession;
    private bool _isRustMiPlayGroupActive;
    private CaptureSelection? _activeMiPlayGroupSelection;
    private string? _activeMiPlayGroupEncoderPath;
    private CastProtocol _activeProtocol = CastProtocol.Dlna;
    private bool _isSpeakerOnlyPlayback = true;
    private double _miPlayTimeOffsetMilliseconds;
    private MiPlayAudioCodecPreference _activeCodecPreference = MiPlayAudioCodecPreference.AutoPreferLowLatency;
    private IReadOnlyList<RendererDevice> _renderers = [];
    private IReadOnlyList<AudioSourceItem> _audioSources = [];
    private long _lifecycleGeneration;
    private int _wirelessMuteGuardCount;
    private int _disposed;

    public CastEngine(
        IAudioSourceCatalog audioCatalog,
        IRendererDiscovery discovery,
        Func<CastCoordinator> coordinatorFactory,
        Func<MiPlaySystemAudioTransmitter> miPlayTransmitterFactory,
        ILocalOutputManager localOutputs,
        IRendererController controller,
        AppSettingsStore settingsStore,
        AppLogger logger,
        bool ownsDiscovery = false,
        bool ownsController = false,
        bool usesLegacySharedMiPlaySession = true,
        Func<string?>? defaultPhysicalOutputEndpointIdProvider = null)
    {
        _audioCatalog = audioCatalog ?? throw new ArgumentNullException(nameof(audioCatalog));
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _coordinatorFactory = coordinatorFactory ?? throw new ArgumentNullException(nameof(coordinatorFactory));
        _miPlayTransmitterFactory = miPlayTransmitterFactory ?? throw new ArgumentNullException(nameof(miPlayTransmitterFactory));
        _localOutputs = localOutputs ?? throw new ArgumentNullException(nameof(localOutputs));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        SettingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ownsDiscovery = ownsDiscovery;
        _ownsController = ownsController;
        _usesLegacySharedMiPlaySession = usesLegacySharedMiPlaySession;
        _defaultPhysicalOutputEndpointIdProvider = defaultPhysicalOutputEndpointIdProvider
            ?? WindowsLocalOutputManager.TryGetDefaultPhysicalOutputEndpointId;

        if (_discovery is RendererDiscoveryService concreteDiscovery)
        {
            concreteDiscovery.SetActiveMiPlayAddressPredicate(IsActiveMiPlayAddress);
            concreteDiscovery.SetSavedPhysicalDefaultEndpointIdProvider(() =>
                _localOutputs is ILocalOutputCapabilities caps ? caps.SavedPhysicalDefaultEndpointId : null);
        }

        if (_controller is RendererController concreteController)
        {
            concreteController.SetActiveMiPlayVolumeLookup(GetActiveMiPlayVolumeBridge);
            concreteController.SetLocalEndpointMutedByCastPredicate(IsLocalEndpointMutedByCast);
        }
    }

    public AppSettingsStore SettingsStore { get; }
    public AppLogger Logger { get; }

    public bool IsVirtualSpeakerAvailable =>
        _localOutputs is ILocalOutputCapabilities capabilities && capabilities.IsVirtualSpeakerAvailable;

    public string? PreferredSilentOutputEndpointId
    {
        get => _localOutputs is ILocalOutputCapabilities capabilities ? capabilities.PreferredSilentOutputEndpointId : null;
        set
        {
            if (_localOutputs is ILocalOutputCapabilities capabilities)
            {
                capabilities.PreferredSilentOutputEndpointId = value;
            }
        }
    }

    public string? ResolvedVirtualSpeakerName =>
        _localOutputs is ILocalOutputCapabilities capabilities ? capabilities.ResolvedVirtualSpeakerName : null;

    public void CopyAudioSpectrumLevels(Span<float> destination) =>
        AudioSpectrumMonitor.Default.CopyLevels(destination);

    public IReadOnlyList<RendererDevice> Renderers => _renderers;
    public IReadOnlyList<AudioSourceItem> AudioSources => _audioSources;

    public bool HasActiveSharedMiPlaySession
    {
        get { lock (_sessionGate) return _activeMiPlaySharedSession is not null || _isRustMiPlayGroupActive; }
    }

    public CastEngineStateSnapshot State
    {
        get
        {
            lock (_sessionGate)
            {
                var activeDlna = _dlnaSessions.Values
                    .Where(s => s.Coordinator.IsCasting)
                    .Select(s => s.Device.Udn);
                var activeMiPlay = _miPlaySessions.Values
                    .Where(s => s.Transmitter.IsActive)
                    .Select(s => s.Device.Udn);
                var activeLocal = _localSpeakerSessions.Values
                    .Select(s => s.Device.Udn);
                var activeUdns = activeDlna.Concat(activeMiPlay).Concat(activeLocal).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var controls = SelectMiPlayPlaybackControls(_miPlaySessions.Values);
                var allPaused = controls.Count > 0 && controls.All(s => s.Transmitter.ReceiverPaused);
                var transportLabel = _activeProtocol switch
                {
                    CastProtocol.MiPlay => $"MiPlay ({_activeCodecPreference})",
                    CastProtocol.LocalSpeaker => "Local Direct",
                    _ => "DLNA",
                };
                return new CastEngineStateSnapshot(
                    _activeProtocol,
                    activeUdns.Length > 0,
                    _activeProtocol == CastProtocol.LocalSpeaker ? false : _isSpeakerOnlyPlayback,
                    _miPlayTimeOffsetMilliseconds,
                    allPaused,
                    activeUdns,
                    transportLabel);
            }
        }
    }

    public event EventHandler<CastEngineStateSnapshot>? StateChanged;
    public event EventHandler<DlnaDiagnosticsEventArgs>? DlnaDiagnosticsChanged;
    public event EventHandler<MiPlayDiagnosticsEventArgs>? MiPlayDiagnosticsChanged;
    public event EventHandler<MiPlayMemberEventArgs>? MiPlayMemberRecovered;
    public event EventHandler<MiPlayMemberEventArgs>? MiPlayMemberFailed;

    public IReadOnlyList<AudioSourceItem> GetAudioSources(bool processMode) =>
        processMode ? _audioCatalog.GetCandidateProcesses() : _audioCatalog.GetOutputDevices();

    public void RefreshAudioSources(bool processMode) =>
        _audioSources = GetAudioSources(processMode);

    public async Task<IReadOnlyList<RendererDevice>> DiscoverRenderersAsync(CancellationToken cancellationToken = default)
    {
        var found = await _discovery.SearchAsync(cancellationToken).ConfigureAwait(false);
        _renderers = found;
        var currentDefaultPhysicalId = _defaultPhysicalOutputEndpointIdProvider();
        var removedStaleLocal = false;
        lock (_sessionGate)
        {
            if (_localSpeakerSessions.Count > 0)
            {
                var staleUdns = _localSpeakerSessions.Keys
                    .Where(udn =>
                        string.IsNullOrWhiteSpace(currentDefaultPhysicalId) ||
                        !string.Equals(udn["local:".Length..], currentDefaultPhysicalId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                foreach (var udn in staleUdns)
                {
                    _localSpeakerSessions.Remove(udn);
                    removedStaleLocal = true;
                }
            }
        }
        if (removedStaleLocal)
        {
            RaiseStateChanged();
        }
        return found;
    }

    public async Task<CastTargetResult[]> StartDlnaTargetsAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool speakerOnly,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(selection);
        long startGen;
        lock (_sessionGate)
        {
            startGen = Volatile.Read(ref _lifecycleGeneration);
            _activeProtocol = CastProtocol.Dlna;
            _isSpeakerOnlyPlayback = speakerOnly;
        }

        var trackMuteGuard = false;
        try
        {
            trackMuteGuard = speakerOnly && !IsVirtualSpeakerAvailable;
            if (trackMuteGuard) Interlocked.Increment(ref _wirelessMuteGuardCount);
            var tasks = targets.Select(target =>
                StartDlnaTargetInternalAsync(target.Renderer, selection, allowMp3Fallback, speakerOnly, target.ChannelRoute, cancellationToken));
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            ReconcileLocalDirectPassThroughAfterNetworkStart(results.Any(r => r.Error is null), startGen);
            RaiseStateChanged();
            return results;
        }
        catch
        {
            ReconcileLocalDirectPassThroughAfterNetworkStart(false, startGen);
            RaiseStateChanged();
            throw;
        }
        finally
        {
            if (trackMuteGuard) Interlocked.Decrement(ref _wirelessMuteGuardCount);
        }
    }

    public async Task<CastTargetResult> StartSingleTargetAsync(
        CastProtocol protocol,
        CastTargetRequest target,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool speakerOnly,
        TimeSpan miPlayTimeOffset,
        MiPlayAudioCodecPreference codecPreference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(selection);

        if (protocol == CastProtocol.LocalSpeaker || IsLocalSpeakerDevice(target.Renderer))
        {
            var localResult = StartLocalDirectPassThrough(target.Renderer, selection, target.ChannelRoute, cancellationToken);
            RaiseStateChanged();
            return localResult;
        }

        long startGen;
        bool hadLocalDirect;
        lock (_sessionGate)
        {
            startGen = Volatile.Read(ref _lifecycleGeneration);
            hadLocalDirect = _localSpeakerSessions.Count > 0;
            _activeProtocol = protocol;
            _isSpeakerOnlyPlayback = speakerOnly;
            _miPlayTimeOffsetMilliseconds = miPlayTimeOffset.TotalMilliseconds;
            _activeCodecPreference = codecPreference;
        }

        var trackMuteGuard = false;
        try
        {
            trackMuteGuard = speakerOnly && !IsVirtualSpeakerAvailable;
            if (trackMuteGuard) Interlocked.Increment(ref _wirelessMuteGuardCount);
            var result = protocol == CastProtocol.MiPlay
                ? await StartMiPlayTargetInternalAsync(
                    target.Renderer,
                    selection,
                    speakerOnly,
                    miPlayTimeOffset,
                    target.ChannelRoute,
                    sharedAudioSession: null,
                    preAcquiredLocalOutputLease: null,
                    originalSelection: selection,
                    encoderPath: null,
                    waitUntilReady: hadLocalDirect,
                    cancellationToken,
                    expectedGeneration: startGen).ConfigureAwait(false)
                : await StartDlnaTargetInternalAsync(
                    target.Renderer,
                    selection,
                    allowMp3Fallback,
                    speakerOnly,
                    target.ChannelRoute,
                    cancellationToken).ConfigureAwait(false);

            ReconcileLocalDirectPassThroughAfterNetworkStart(result.Error is null, startGen);
            RaiseStateChanged();
            return result;
        }
        catch
        {
            ReconcileLocalDirectPassThroughAfterNetworkStart(false, startGen);
            RaiseStateChanged();
            throw;
        }
        finally
        {
            if (trackMuteGuard) Interlocked.Decrement(ref _wirelessMuteGuardCount);
        }
    }

    public async Task<CastTargetResult[]> StartMiPlayGroupAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        MiPlayAudioCodecPreference codecPreference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(selection);
        if (targets.Count == 0) return [];

        long startGen;
        lock (_sessionGate)
        {
            startGen = Volatile.Read(ref _lifecycleGeneration);
            _activeProtocol = CastProtocol.MiPlay;
            _isSpeakerOnlyPlayback = speakerOnly;
            _miPlayTimeOffsetMilliseconds = timeOffset.TotalMilliseconds;
            _activeCodecPreference = codecPreference;
        }

        var trackMuteGuard = false;
        try
        {
            trackMuteGuard = speakerOnly && !IsVirtualSpeakerAvailable;
            if (trackMuteGuard) Interlocked.Increment(ref _wirelessMuteGuardCount);
            if (targets.Count == 1)
            {
                var single = await StartMiPlayTargetInternalAsync(
                    targets[0].Renderer,
                    selection,
                    speakerOnly,
                    timeOffset,
                    targets[0].ChannelRoute,
                    sharedAudioSession: null,
                    preAcquiredLocalOutputLease: null,
                    originalSelection: selection,
                    encoderPath: null,
                    waitUntilReady: true,
                    cancellationToken,
                    expectedGeneration: startGen).ConfigureAwait(false);
                ReconcileLocalDirectPassThroughAfterNetworkStart(single.Error is null, startGen);
                RaiseStateChanged();
                return [single];
            }

            var localOutputLeases = new ILocalOutputLease?[targets.Count];
            MiPlaySharedAudioSession? sharedCapture = null;
            try
            {
                var captureSelection = selection;
                if (speakerOnly)
                {
                    for (var index = 0; index < targets.Count; index++)
                    {
                        localOutputLeases[index] = await _localOutputs.RouteForCastAsync(selection, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    if (Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0)
                    {
                        foreach (var lease in localOutputLeases)
                        {
                            if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                        }
                        return targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray();
                    }
                    captureSelection = localOutputLeases[0]!.CaptureSelection;
                    if (localOutputLeases.Any(lease =>
                            lease is null || !Equals(lease.CaptureSelection, captureSelection)))
                    {
                        throw new InvalidOperationException(
                            "A MiPlay stereo group must capture one common routed output.");
                    }
                }

                var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();
                if (!_usesLegacySharedMiPlaySession)
                {
                    var groupSync = new MiPlayPairSynchronization(targets.Count);
                    var rustStartTasks = new Task<CastTargetResult>[targets.Count];
                    for (var index = 0; index < targets.Count; index++)
                    {
                        rustStartTasks[index] = StartMiPlayTargetInternalAsync(
                            targets[index].Renderer,
                            captureSelection,
                            speakerOnly,
                            timeOffset,
                            targets[index].ChannelRoute,
                            sharedAudioSession: null,
                            preAcquiredLocalOutputLease: localOutputLeases[index],
                            originalSelection: selection,
                            encoderPath: encoderPath,
                            waitUntilReady: true,
                            cancellationToken,
                            pairSynchronization: groupSync,
                            expectedGeneration: startGen);
                        localOutputLeases[index] = null;
                    }

                    var rustResults = await Task.WhenAll(rustStartTasks).ConfigureAwait(false);
                    var isStale = Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0;
                    var firstFailure = rustResults.FirstOrDefault(r => r.Error is not null)?.Error;
                    if (isStale)
                    {
                        groupSync.Break(new OperationCanceledException("Group start superseded by StopAll."));
                        return rustResults;
                    }
                    if (firstFailure is not null)
                    {
                        groupSync.Break(firstFailure);
                        await Task.WhenAll(targets.Select(t => StopTargetAsync(t.Renderer.Udn))).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (_sessionGate)
                        {
                            if (Volatile.Read(ref _lifecycleGeneration) == startGen && Volatile.Read(ref _disposed) == 0)
                            {
                                _isRustMiPlayGroupActive = true;
                                _activeMiPlayGroupSelection = selection;
                                _activeMiPlayGroupEncoderPath = encoderPath;
                            }
                        }
                    }

                    ReconcileLocalDirectPassThroughAfterNetworkStart(firstFailure is null, startGen);
                    RaiseStateChanged();
                    return rustResults;
                }

                sharedCapture = await MiPlaySharedAudioSession.StartAsync(
                    _audioCatalog,
                    captureSelection,
                    targets.Select(t => t.ChannelRoute).ToArray(),
                    encoderPath,
                    cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0)
                {
                    await sharedCapture.DisposeAsync().ConfigureAwait(false);
                    foreach (var lease in localOutputLeases)
                    {
                        if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                    }
                    return targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray();
                }

                var startTasks = new Task<CastTargetResult>[targets.Count];
                for (var index = 0; index < targets.Count; index++)
                {
                    startTasks[index] = StartMiPlayTargetInternalAsync(
                        targets[index].Renderer,
                        captureSelection,
                        speakerOnly,
                        timeOffset,
                        targets[index].ChannelRoute,
                        sharedAudioSession: sharedCapture,
                        preAcquiredLocalOutputLease: localOutputLeases[index],
                        originalSelection: selection,
                        encoderPath: encoderPath,
                        waitUntilReady: true,
                        cancellationToken,
                        expectedGeneration: startGen);
                    localOutputLeases[index] = null;
                }

                var results = await Task.WhenAll(startTasks).ConfigureAwait(false);
                var legacyStale = Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0;
                var legacySuccess = !legacyStale && results.All(r => r.Error is null);
                if (legacyStale)
                {
                    await sharedCapture.DisposeAsync().ConfigureAwait(false);
                    return results;
                }
                if (!legacySuccess)
                {
                    await Task.WhenAll(targets.Select(t => StopTargetAsync(t.Renderer.Udn))).ConfigureAwait(false);
                    await sharedCapture.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    lock (_sessionGate)
                    {
                        if (Volatile.Read(ref _lifecycleGeneration) == startGen && Volatile.Read(ref _disposed) == 0)
                        {
                            _activeMiPlaySharedSession = sharedCapture;
                            _activeMiPlayGroupSelection = selection;
                            _activeMiPlayGroupEncoderPath = encoderPath;
                        }
                    }
                }

                ReconcileLocalDirectPassThroughAfterNetworkStart(legacySuccess, startGen);
                RaiseStateChanged();
                return results;
            }
            catch
            {
                if (Volatile.Read(ref _lifecycleGeneration) == startGen)
                {
                    await Task.WhenAll(targets.Select(t => StopTargetAsync(t.Renderer.Udn))).ConfigureAwait(false);
                }
                if (sharedCapture is not null)
                {
                    await sharedCapture.DisposeAsync().ConfigureAwait(false);
                }
                foreach (var lease in localOutputLeases)
                {
                    if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                }
                throw;
            }
        }
        catch
        {
            ReconcileLocalDirectPassThroughAfterNetworkStart(false, startGen);
            RaiseStateChanged();
            throw;
        }
        finally
        {
            if (trackMuteGuard) Interlocked.Decrement(ref _wirelessMuteGuardCount);
        }
    }

    public async Task<CastTargetResult[]> UpdateMiPlayGroupAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(selection);

        MiPlaySharedAudioSession? sharedSession;
        bool isRustGroup;
        MiPlaySessionHandle[] current;
        string? encoderPath;
        long startGen;
        lock (_sessionGate)
        {
            startGen = Volatile.Read(ref _lifecycleGeneration);
            sharedSession = _activeMiPlaySharedSession;
            isRustGroup = _isRustMiPlayGroupActive;
            if (sharedSession is null && !isRustGroup)
            {
                throw new InvalidOperationException("No active shared MiPlay group exists.");
            }
            current = sharedSession is not null
                ? [.. _miPlaySessions.Values.Where(s => ReferenceEquals(s.SharedAudioSession, sharedSession))]
                : [.. _miPlaySessions.Values];
            _activeMiPlayGroupSelection = selection;
            _isSpeakerOnlyPlayback = speakerOnly;
            _miPlayTimeOffsetMilliseconds = timeOffset.TotalMilliseconds;
            encoderPath = _activeMiPlayGroupEncoderPath;
        }

        if (encoderPath is null)
        {
            throw new InvalidOperationException("The active MiPlay group does not have an encoder path.");
        }

        var targetsByUdn = targets.ToDictionary(t => t.Renderer.Udn, StringComparer.OrdinalIgnoreCase);
        var currentByUdn = current.ToDictionary(s => s.Device.Udn, StringComparer.OrdinalIgnoreCase);
        var pureDepartures = current.Where(s => !targetsByUdn.ContainsKey(s.Device.Udn)).ToList();
        var results = new List<CastTargetResult>();

        bool IsSuperseded() =>
            Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0;

        async Task RemoveMemberAsync(MiPlaySessionHandle session)
        {
            lock (_sessionGate)
            {
                if (_miPlaySessions.TryGetValue(session.Device.Udn, out var active) &&
                    ReferenceEquals(active, session))
                {
                    _miPlaySessions.Remove(session.Device.Udn);
                }
            }
            currentByUdn.Remove(session.Device.Udn);
            pureDepartures.Remove(session);
            await StopAndDisposeAsync(session).ConfigureAwait(false);
        }

        async Task<bool> AddMemberAsync(CastTargetRequest target)
        {
            if (IsSuperseded()) return false;
            var result = await StartMiPlayTargetInternalAsync(
                target.Renderer,
                selection,
                speakerOnly,
                timeOffset,
                target.ChannelRoute,
                sharedAudioSession: sharedSession,
                preAcquiredLocalOutputLease: null,
                originalSelection: selection,
                encoderPath: encoderPath,
                waitUntilReady: true,
                cancellationToken,
                expectedGeneration: startGen).ConfigureAwait(false);
            results.Add(result);
            if (result.Error is not null || IsSuperseded()) return false;
            lock (_sessionGate)
            {
                if (IsSuperseded() || !_miPlaySessions.TryGetValue(target.Renderer.Udn, out var added))
                {
                    return false;
                }
                currentByUdn[target.Renderer.Udn] = added;
                _pendingMiPlayRejoins.Remove(target.Renderer.Udn);
            }
            return true;
        }

        lock (_sessionGate)
        {
            foreach (var pendingUdn in _pendingMiPlayRejoins.Keys
                         .Where(udn => !targetsByUdn.ContainsKey(udn))
                         .ToArray())
            {
                _pendingMiPlayRejoins.Remove(pendingUdn);
            }
        }

        foreach (var target in targets.Where(t => !currentByUdn.ContainsKey(t.Renderer.Udn)))
        {
            if (IsSuperseded()) return [.. results];
            if (currentByUdn.Count >= 63)
            {
                var slot = pureDepartures.FirstOrDefault() ??
                    throw new InvalidOperationException(
                        "The active MiPlay group has no membership slot for a new receiver.");
                await RemoveMemberAsync(slot).ConfigureAwait(false);
                if (IsSuperseded()) return [.. results];
            }
            if (!await AddMemberAsync(target).ConfigureAwait(false))
            {
                if (!IsSuperseded()) RaiseStateChanged();
                return [.. results];
            }
        }

        foreach (var target in targets)
        {
            if (IsSuperseded()) return [.. results];
            if (!currentByUdn.TryGetValue(target.Renderer.Udn, out var existing) ||
                existing.ChannelRoute == target.ChannelRoute)
            {
                continue;
            }
            await RemoveMemberAsync(existing).ConfigureAwait(false);
            if (IsSuperseded()) return [.. results];
            if (!await AddMemberAsync(target).ConfigureAwait(false))
            {
                if (!IsSuperseded()) RaiseStateChanged();
                return [.. results];
            }
        }

        foreach (var departed in pureDepartures.ToArray())
        {
            if (IsSuperseded()) return [.. results];
            await RemoveMemberAsync(departed).ConfigureAwait(false);
        }

        if (!IsSuperseded()) RaiseStateChanged();
        return results.Count == 0
            ? targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray()
            : [.. results];
    }

    public async Task StopTargetAsync(string udn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udn);
        DlnaSessionHandle? dlnaSession;
        MiPlaySessionHandle? miPlaySession;
        lock (_sessionGate)
        {
            _dlnaSessions.Remove(udn, out dlnaSession);
            _miPlaySessions.Remove(udn, out miPlaySession);
            _localSpeakerSessions.Remove(udn);
            _pendingMiPlayRejoins.Remove(udn);
            if (_miPlaySessions.Count == 0 && _activeMiPlaySharedSession is null)
            {
                _isRustMiPlayGroupActive = false;
            }
        }

        var tasks = new List<Task>(2);
        if (dlnaSession is not null) tasks.Add(StopAndDisposeAsync(dlnaSession));
        if (miPlaySession is not null) tasks.Add(StopAndDisposeAsync(miPlaySession));
        await Task.WhenAll(tasks).ConfigureAwait(false);
        RaiseStateChanged();
    }

    public async Task StopAllAsync()
    {
        DlnaSessionHandle[] dlnaSessions;
        MiPlaySessionHandle[] miPlaySessions;
        MiPlaySharedAudioSession? sharedSession;
        lock (_sessionGate)
        {
            Interlocked.Increment(ref _lifecycleGeneration);
            dlnaSessions = [.. _dlnaSessions.Values];
            miPlaySessions = [.. _miPlaySessions.Values];
            sharedSession = _activeMiPlaySharedSession;
            _dlnaSessions.Clear();
            _miPlaySessions.Clear();
            _localSpeakerSessions.Clear();
            _recoveringMiPlayMembers.Clear();
            _pendingMiPlayRejoins.Clear();
            _activeMiPlaySharedSession = null;
            _isRustMiPlayGroupActive = false;
            _activeMiPlayGroupSelection = null;
            _activeMiPlayGroupEncoderPath = null;
        }

        await Task.WhenAll(
            dlnaSessions.Select(StopAndDisposeAsync)
                .Concat(miPlaySessions.Select(StopAndDisposeAsync))).ConfigureAwait(false);
        if (sharedSession is not null)
        {
            await sharedSession.DisposeAsync().ConfigureAwait(false);
        }
        AudioSpectrumMonitor.Default.Reset();
        RaiseStateChanged();
    }

    public async Task SwitchAudioSourceWhileCastingAsync(
        CaptureSelection previousSelection,
        CaptureSelection nextSelection,
        bool speakerOnly,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previousSelection);
        ArgumentNullException.ThrowIfNull(nextSelection);

        var changedDlna = new List<DlnaSessionHandle>();
        var changedMiPlay = new List<MiPlaySessionHandle>();
        ISwitchableLocalOutputManager? routeController = null;
        var routeChanged = false;
        try
        {
            DlnaSessionHandle[] dlnaSessions;
            MiPlaySessionHandle[] miPlaySessions;
            LocalSpeakerSessionHandle[] localSessions;
            lock (_sessionGate)
            {
                dlnaSessions = [.. _dlnaSessions.Values.Where(s => s.Coordinator.IsCasting)];
                miPlaySessions = [.. _miPlaySessions.Values.Where(s => s.Transmitter.IsActive)];
                localSessions = [.. _localSpeakerSessions.Values];
            }

            if (localSessions.Length > 0 && dlnaSessions.Length == 0 && miPlaySessions.Length == 0)
            {
                var currentDefaultPhysicalId = _defaultPhysicalOutputEndpointIdProvider();
                var matchesAllLocal = !string.IsNullOrWhiteSpace(currentDefaultPhysicalId) &&
                    localSessions.All(s =>
                        nextSelection is CaptureSelection.SystemMix sm &&
                        string.Equals(sm.EndpointId, s.Device.Udn["local:".Length..], StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(currentDefaultPhysicalId, sm.EndpointId, StringComparison.OrdinalIgnoreCase));
                if (!matchesAllLocal)
                {
                    throw new InvalidOperationException(SystemLanguage.Select(
                        "本机零延迟直出仅支持当前系统默认物理扬声器的系统全部声音；请先停止本机直出后再切换音频来源。",
                        "0 ms PC direct pass-through only applies to full system audio on the default physical PC speaker. Stop local pass-through before switching audio sources."));
                }
                return;
            }

            var captureSelection = nextSelection;
            if (speakerOnly && (dlnaSessions.Length > 0 || miPlaySessions.Length > 0))
            {
                routeController = _localOutputs as ISwitchableLocalOutputManager ??
                    throw new NotSupportedException(SystemLanguage.Select(
                        "当前本机音频路由不支持投送中切换来源。",
                        "The current local-output router cannot switch sources while casting."));
                captureSelection = await routeController.SwitchActiveRouteAsync(nextSelection, cancellationToken)
                    .ConfigureAwait(false);
                routeChanged = !Equals(previousSelection, nextSelection);
            }

            foreach (var session in dlnaSessions)
            {
                changedDlna.Add(session);
                await session.Coordinator.SetCaptureSelectionAsync(nextSelection, captureSelection, cancellationToken)
                    .ConfigureAwait(false);
            }
            foreach (var session in miPlaySessions)
            {
                changedMiPlay.Add(session);
                await session.Transmitter.SetCaptureSelectionAsync(captureSelection, cancellationToken)
                    .ConfigureAwait(false);
                session.OriginalSelection = nextSelection;
            }

            lock (_sessionGate)
            {
                if (_activeMiPlayGroupSelection is not null)
                {
                    _activeMiPlayGroupSelection = nextSelection;
                }
            }
            RaiseStateChanged();
        }
        catch
        {
            var rollbackCapture = previousSelection;
            if (speakerOnly && routeChanged && routeController is not null)
            {
                try
                {
                    rollbackCapture = await routeController.SwitchActiveRouteAsync(previousSelection, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception rollbackEx)
                {
                    Logger.Error(SystemLanguage.Select(
                        "恢复原音频路由失败",
                        "Failed to restore the previous audio route"), rollbackEx);
                }
            }

            foreach (var session in changedMiPlay.AsEnumerable().Reverse())
            {
                try
                {
                    await session.Transmitter.SetCaptureSelectionAsync(rollbackCapture, CancellationToken.None)
                        .ConfigureAwait(false);
                    session.OriginalSelection = previousSelection;
                }
                catch { }
            }
            foreach (var session in changedDlna.AsEnumerable().Reverse())
            {
                try
                {
                    await session.Coordinator.SetCaptureSelectionAsync(previousSelection, rollbackCapture, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }
            }
            throw;
        }
    }

    public async Task SetSpeakerOnlyWhileCastingAsync(
        bool speakerOnly,
        CancellationToken cancellationToken = default)
    {
        var changedDlna = new List<DlnaSessionHandle>();
        var changedMiPlay = new List<MiPlaySessionHandle>();
        try
        {
            DlnaSessionHandle[] dlnaSessions;
            MiPlaySessionHandle[] miPlaySessions;
            lock (_sessionGate)
            {
                dlnaSessions = [.. _dlnaSessions.Values];
                miPlaySessions = [.. _miPlaySessions.Values];
            }

            foreach (var session in dlnaSessions)
            {
                await session.Coordinator.SetMuteLocalOutputAsync(speakerOnly, cancellationToken)
                    .ConfigureAwait(false);
                changedDlna.Add(session);
            }
            if (speakerOnly)
            {
                foreach (var session in miPlaySessions)
                {
                    await SetMiPlaySpeakerOnlyPlaybackInternalAsync(session, true, cancellationToken)
                        .ConfigureAwait(false);
                    changedMiPlay.Add(session);
                }
            }
            else
            {
                // Release all local-output leases first so SharedLocalOutputManager restores
                // Windows' default playback endpoint before we switch capture back to it.
                foreach (var session in miPlaySessions)
                {
                    var lease = session.LocalMuteLease;
                    session.LocalMuteLease = null;
                    if (lease is not null)
                    {
                        await lease.DisposeAsync().ConfigureAwait(false);
                    }
                    changedMiPlay.Add(session);
                }

                CaptureSelection? resolvedSystemMix = null;
                foreach (var session in miPlaySessions)
                {
                    var targetSelection = session.OriginalSelection;
                    if (targetSelection is CaptureSelection.SystemMix)
                    {
                        if (resolvedSystemMix is null)
                        {
                            var liveDefault = _audioCatalog.GetOutputDevices().FirstOrDefault();
                            resolvedSystemMix = liveDefault is not null
                                ? new CaptureSelection.SystemMix(liveDefault.Id, liveDefault.DisplayName)
                                : targetSelection;
                        }
                        targetSelection = resolvedSystemMix;
                        session.OriginalSelection = targetSelection;
                    }
                    await session.Transmitter.SetCaptureSelectionAsync(targetSelection, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (resolvedSystemMix is not null)
                {
                    lock (_sessionGate)
                    {
                        if (_activeMiPlayGroupSelection is CaptureSelection.SystemMix)
                        {
                            _activeMiPlayGroupSelection = resolvedSystemMix;
                        }
                    }
                }
            }

            lock (_sessionGate) _isSpeakerOnlyPlayback = speakerOnly;
            RaiseStateChanged();
        }
        catch
        {
            foreach (var session in changedMiPlay.AsEnumerable().Reverse())
            {
                try { await SetMiPlaySpeakerOnlyPlaybackInternalAsync(session, !speakerOnly, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            }
            foreach (var session in changedDlna.AsEnumerable().Reverse())
            {
                try { await session.Coordinator.SetMuteLocalOutputAsync(!speakerOnly).ConfigureAwait(false); }
                catch { }
            }
            throw;
        }
    }

    public async Task SetMiPlayTimeOffsetAsync(TimeSpan timeOffset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clampedMs = Math.Clamp(timeOffset.TotalMilliseconds, 0, 2_000);
        var clamped = TimeSpan.FromMilliseconds(clampedMs);
        MiPlaySessionHandle[] activeSessions;
        lock (_sessionGate)
        {
            _miPlayTimeOffsetMilliseconds = clampedMs;
            activeSessions = _miPlaySessions.Values
                .Where(s => s.Transmitter.IsActive)
                .ToArray();
        }
        if (activeSessions.Length > 0)
        {
            await Task.WhenAll(activeSessions.Select(async session =>
            {
                try
                {
                    await session.Transmitter.SetPlaybackDelayAsync(clamped, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Error(
                        $"Failed to update MiPlay TIME_OFFSET to {clampedMs:0} ms on {session.Device.FriendlyName}",
                        ex);
                }
            })).ConfigureAwait(false);
        }
        RaiseStateChanged();
    }

    public async Task<bool> ToggleMiPlayPlaybackAsync(CancellationToken cancellationToken = default)
    {
        MiPlaySessionHandle[] sessions;
        lock (_sessionGate) sessions = [.. _miPlaySessions.Values];
        var controls = SelectMiPlayPlaybackControls(sessions);
        if (controls.Count == 0)
        {
            throw new InvalidOperationException("No streaming MiPlay session is available.");
        }

        var sendResume = controls.All(s => s.Transmitter.ReceiverPaused);
        await SetMiPlayPausedAsync(!sendResume, cancellationToken).ConfigureAwait(false);
        return sendResume;
    }

    public async Task SetMiPlayPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        MiPlaySessionHandle[] sessions;
        lock (_sessionGate) sessions = [.. _miPlaySessions.Values];
        var controls = SelectMiPlayPlaybackControls(sessions);
        if (controls.Count == 0) return;

        if (paused)
        {
            await Task.WhenAll(controls.Select(s => s.Transmitter.PauseReceiverAsync(cancellationToken)))
                .ConfigureAwait(false);
        }
        else
        {
            await Task.WhenAll(controls.Select(s => s.Transmitter.ResumeReceiverAsync(cancellationToken)))
                .ConfigureAwait(false);
        }
        RaiseStateChanged();
    }

    public Task<int?> GetRendererVolumeAsync(RendererDevice device, CancellationToken cancellationToken = default) =>
        _controller.GetVolumeAsync(device, cancellationToken);

    public Task SetRendererVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken = default) =>
        _controller.SetVolumeAsync(device, volume, cancellationToken);

    private bool IsActiveMiPlayAddress(IPAddress address)
    {
        lock (_sessionGate)
        {
            return _miPlaySessions.Values.Any(s =>
                s.Transmitter.IsActive && s.Device.Address.Equals(address));
        }
    }

    private MiPlayActiveVolumeBridge? GetActiveMiPlayVolumeBridge(string udn)
    {
        MiPlaySessionHandle? session;
        lock (_sessionGate)
        {
            _miPlaySessions.TryGetValue(udn, out session);
        }
        if (session is null || !session.Transmitter.IsActive)
        {
            return null;
        }

        var state = session.Transmitter.Diagnostics.State == MiPlayCastState.Streaming
            ? MiPlayVolumeBridgeState.Streaming
            : MiPlayVolumeBridgeState.Connecting;
        return new MiPlayActiveVolumeBridge(
            state,
            () => session.Transmitter.ReceiverVolume,
            (vol, ct) => session.Transmitter.SetReceiverVolumeAsync(vol, ct),
            (vol, ct) => session.Transmitter.QueuePendingVolumeAsync(vol, ct));
    }

    public bool HasActiveSession(string udn)
    {
        lock (_sessionGate)
        {
            return (_dlnaSessions.TryGetValue(udn, out var dlna) && dlna.Coordinator.IsCasting) ||
                   (_miPlaySessions.TryGetValue(udn, out var miPlay) && miPlay.Transmitter.IsActive) ||
                   _localSpeakerSessions.ContainsKey(udn);
        }
    }

    public bool IsMiPlaySessionStreaming(string udn)
    {
        lock (_sessionGate)
        {
            return _miPlaySessions.TryGetValue(udn, out var session) &&
                   session.Transmitter.Diagnostics.State == MiPlayCastState.Streaming;
        }
    }

    public bool CanToggleMiPlayPlayback()
    {
        lock (_sessionGate) return SelectMiPlayPlaybackControls(_miPlaySessions.Values).Count > 0;
    }

    public bool AreAllMiPlayControlsPaused()
    {
        lock (_sessionGate)
        {
            var controls = SelectMiPlayPlaybackControls(_miPlaySessions.Values);
            return controls.Count > 0 && controls.All(s => s.Transmitter.ReceiverPaused);
        }
    }

    public bool HasStreamingMiPlaySession()
    {
        lock (_sessionGate)
        {
            return _miPlaySessions.Values.Any(s => s.Transmitter.Diagnostics.State == MiPlayCastState.Streaming);
        }
    }

    public int GetActiveSessionCount()
    {
        lock (_sessionGate)
        {
            return _dlnaSessions.Values.Count(s => s.Coordinator.IsCasting) +
                   _miPlaySessions.Values.Count(s => s.Transmitter.IsActive) +
                   _localSpeakerSessions.Count;
        }
    }

    public (CastDiagnostics[] Dlna, MiPlayCastDiagnostics[] MiPlay) GetActiveDiagnostics()
    {
        lock (_sessionGate)
        {
            return (
                [.. _dlnaSessions.Values
                    .Where(s => s.Coordinator.IsCasting)
                    .Select(s => s.Coordinator.Diagnostics)],
                [.. _miPlaySessions.Values
                    .Where(s => s.Transmitter.IsActive)
                    .Select(s => s.Transmitter.Diagnostics)]);
        }
    }

    public IReadOnlyList<MiPlayCastDiagnostics> GetAllMiPlayDiagnostics()
    {
        lock (_sessionGate)
        {
            return [.. _miPlaySessions.Values.Select(s => s.Diagnostics)];
        }
    }

    public IReadOnlyList<MiPlayMemberStatus> GetMiPlayMemberStatuses()
    {
        lock (_sessionGate)
        {
            return [.. _miPlaySessions.Values
                .Where(s => s.Transmitter.IsActive)
                .OrderBy(s => s.Device.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .Select(s => new MiPlayMemberStatus(s.Device, s.Diagnostics, s.Transmitter.ReceiverPaused))];
        }
    }

    public IReadOnlyList<ActiveCastSpeakerStatus> GetActiveSpeakerStatuses()
    {
        var items = new List<ActiveCastSpeakerStatus>();
        lock (_sessionGate)
        {
            foreach (var session in _dlnaSessions.Values)
            {
                if (!session.Coordinator.IsCasting) continue;
                var diag = session.Coordinator.Diagnostics;
                var displayState = diag.State switch
                {
                    CastSessionState.Streaming => CastSpeakerDisplayState.Streaming,
                    CastSessionState.Recovering => CastSpeakerDisplayState.Recovering,
                    CastSessionState.Connecting or CastSessionState.Discovering => CastSpeakerDisplayState.Connecting,
                    CastSessionState.Stopping => CastSpeakerDisplayState.Stopping,
                    CastSessionState.Error => CastSpeakerDisplayState.Error,
                    _ => CastSpeakerDisplayState.Preparing,
                };
                var protocolSummary = diag.Profile switch
                {
                    StreamProfile.PcmWave => "DLNA PCM / WAV",
                    StreamProfile.Mp3Cbr320 => "DLNA MP3 320 kbps",
                    _ => "DLNA",
                };
                items.Add(new ActiveCastSpeakerStatus(
                    session.Device.Udn,
                    session.Device.FriendlyName,
                    CastProtocol.Dlna,
                    session.ChannelRoute,
                    displayState,
                    protocolSummary,
                    diag.BufferedMilliseconds,
                    ReceiverLatencyMilliseconds: null,
                    BitrateKbps: diag.Profile == StreamProfile.Mp3Cbr320 ? 320 : null,
                    AccessUnits: 0,
                    RtpFrames: 0,
                    diag.Overruns,
                    diag.Underruns,
                    diag.LastError));
            }

            foreach (var session in _miPlaySessions.Values)
            {
                if (!session.Transmitter.IsActive) continue;
                var diag = session.Diagnostics;
                var displayState = diag.State switch
                {
                    MiPlayCastState.Streaming when session.Transmitter.ReceiverPaused => CastSpeakerDisplayState.Paused,
                    MiPlayCastState.Streaming => CastSpeakerDisplayState.Streaming,
                    MiPlayCastState.AwaitingReceiver => CastSpeakerDisplayState.AwaitingReceiver,
                    MiPlayCastState.Connecting or MiPlayCastState.Bootstrapping => CastSpeakerDisplayState.Connecting,
                    MiPlayCastState.Stopping => CastSpeakerDisplayState.Stopping,
                    MiPlayCastState.Error => CastSpeakerDisplayState.Error,
                    _ => CastSpeakerDisplayState.Preparing,
                };
                var protocolSummary = FormatMiPlayProtocolSummary(diag);
                var bitrateKbps = diag.ReceiverReportedBitrate is int bps && bps > 0 ? bps / 1000 : (int?)null;
                items.Add(new ActiveCastSpeakerStatus(
                    session.Device.Udn,
                    session.Device.FriendlyName,
                    CastProtocol.MiPlay,
                    session.ChannelRoute,
                    displayState,
                    protocolSummary,
                    diag.BufferedMilliseconds,
                    diag.ReceiverReportedLatencyMilliseconds,
                    bitrateKbps,
                    diag.AccessUnits,
                    diag.RtpFrames,
                    diag.Overruns,
                    diag.Underruns,
                    diag.LastError));
            }

            foreach (var local in _localSpeakerSessions.Values)
            {
                items.Add(new ActiveCastSpeakerStatus(
                    local.Device.Udn,
                    local.Device.FriendlyName,
                    CastProtocol.LocalSpeaker,
                    local.ChannelRoute,
                    CastSpeakerDisplayState.Streaming,
                    SystemLanguage.Select("本机原生直出", "Native PC direct"),
                    BufferedMilliseconds: 0,
                    ReceiverLatencyMilliseconds: 0,
                    BitrateKbps: null,
                    AccessUnits: 0,
                    RtpFrames: 0,
                    Overruns: 0,
                    Underruns: 0,
                    LastError: null));
            }
        }

        items.Sort((a, b) =>
        {
            var routeCmp = GetChannelSortOrder(a.ChannelRoute).CompareTo(GetChannelSortOrder(b.ChannelRoute));
            return routeCmp != 0
                ? routeCmp
                : StringComparer.CurrentCultureIgnoreCase.Compare(a.FriendlyName, b.FriendlyName);
        });
        return items;
    }

    private static int GetChannelSortOrder(AudioChannelRoute route) => route switch
    {
        AudioChannelRoute.LeftAsMono => 0,
        AudioChannelRoute.RightAsMono => 1,
        _ => 2,
    };

    private static string FormatMiPlayProtocolSummary(MiPlayCastDiagnostics diagnostics)
    {
        if (string.IsNullOrWhiteSpace(diagnostics.NegotiatedCodecLabel))
        {
            return "MiPlay AAC";
        }
        var proto = diagnostics.NegotiatedUseV2.HasValue
            ? (diagnostics.NegotiatedUseV2.Value ? " · V2" : " · V1")
            : string.Empty;
        var enc = diagnostics.MediaEncrypted == true ? " AES" : string.Empty;
        return $"MiPlay {diagnostics.NegotiatedCodecLabel}{proto}{enc}";
    }

    public IReadOnlyList<(RendererDevice Device, AudioChannelRoute ChannelRoute)> GetPendingMiPlayRejoins()
    {
        lock (_sessionGate)
        {
            return [.. _pendingMiPlayRejoins.Values.Select(p => (p.Device, p.ChannelRoute))];
        }
    }

    public async Task<bool> TryRejoinPendingMiPlayMemberAsync(
        RendererDevice device,
        AudioChannelRoute channelRoute,
        CancellationToken cancellationToken = default)
    {
        await _groupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MiPlaySharedAudioSession? sharedSession;
            bool isRustGroup;
            CaptureSelection? selection;
            string? encoderPath;
            double offsetMs;
            bool speakerOnly;
            lock (_sessionGate)
            {
                if (!_pendingMiPlayRejoins.ContainsKey(device.Udn)) return false;
                sharedSession = _activeMiPlaySharedSession;
                isRustGroup = _isRustMiPlayGroupActive;
                selection = _activeMiPlayGroupSelection;
                encoderPath = _activeMiPlayGroupEncoderPath;
                offsetMs = _miPlayTimeOffsetMilliseconds;
                speakerOnly = _isSpeakerOnlyPlayback;
            }

            if ((sharedSession is null && !isRustGroup) || selection is null || encoderPath is null)
            {
                lock (_sessionGate) _pendingMiPlayRejoins.Remove(device.Udn);
                return false;
            }

            var result = await StartMiPlayTargetInternalAsync(
                device,
                selection,
                speakerOnly,
                TimeSpan.FromMilliseconds(offsetMs),
                channelRoute,
                sharedAudioSession: sharedSession,
                preAcquiredLocalOutputLease: null,
                originalSelection: selection,
                encoderPath: encoderPath,
                waitUntilReady: true,
                cancellationToken).ConfigureAwait(false);

            if (result.Error is not null)
            {
                return false;
            }

            lock (_sessionGate) _pendingMiPlayRejoins.Remove(device.Udn);
            MiPlayMemberRecovered?.Invoke(this, new MiPlayMemberEventArgs(
                device,
                channelRoute,
                SystemLanguage.Select(
                    $"{device.FriendlyName} 已重新加入共享播放",
                    $"{device.FriendlyName} rejoined shared playback.")));
            RaiseStateChanged();
            return true;
        }
        finally
        {
            _groupGate.Release();
        }
    }

    public async Task RecoverStalledMiPlayMemberAsync(
        RendererDevice device,
        Func<RendererDevice, AudioChannelRoute, bool> isStillAssigned,
        CancellationToken cancellationToken = default)
    {
        await _groupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MiPlaySessionHandle? failed;
            MiPlaySharedAudioSession? sharedSession;
            bool isRustGroup;
            CaptureSelection? selection;
            string? encoderPath;
            double offsetMs;
            bool speakerOnly;
            lock (_sessionGate)
            {
                if (!_recoveringMiPlayMembers.Add(device.Udn)) return;
                if (!_miPlaySessions.Remove(device.Udn, out failed))
                {
                    _recoveringMiPlayMembers.Remove(device.Udn);
                    return;
                }
                sharedSession = failed.SharedAudioSession;
                isRustGroup = _isRustMiPlayGroupActive;
                selection = _activeMiPlayGroupSelection;
                encoderPath = _activeMiPlayGroupEncoderPath;
                offsetMs = _miPlayTimeOffsetMilliseconds;
                speakerOnly = _isSpeakerOnlyPlayback;
            }

            try
            {
                await StopAndDisposeAsync(failed).ConfigureAwait(false);
                if ((sharedSession is null && !isRustGroup) || selection is null || encoderPath is null)
                {
                    throw new InvalidOperationException(
                        "The stalled MiPlay receiver is not part of a recoverable shared group.");
                }

                Exception? lastFailure = null;
                foreach (var delayMs in new[] { 500, 1_000, 2_000, 3_000, 5_000 })
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    if (!isStillAssigned(device, failed.ChannelRoute)) return;

                    var result = await StartMiPlayTargetInternalAsync(
                        device,
                        selection,
                        speakerOnly,
                        TimeSpan.FromMilliseconds(offsetMs),
                        failed.ChannelRoute,
                        sharedAudioSession: sharedSession,
                        preAcquiredLocalOutputLease: null,
                        originalSelection: selection,
                        encoderPath: encoderPath,
                        waitUntilReady: true,
                        cancellationToken).ConfigureAwait(false);
                    if (result.Error is null)
                    {
                        MiPlayMemberRecovered?.Invoke(this, new MiPlayMemberEventArgs(
                            device,
                            failed.ChannelRoute,
                            SystemLanguage.Select(
                                $"{device.FriendlyName} 长时间阻塞后已重新加入共享播放",
                                $"{device.FriendlyName} rejoined shared playback after a long transport stall")));
                        RaiseStateChanged();
                        return;
                    }
                    lastFailure = result.Error;
                }

                var waitsForRediscovery = false;
                lock (_sessionGate)
                {
                    var hasRemainingGroup = sharedSession is not null
                        ? ReferenceEquals(_activeMiPlaySharedSession, sharedSession) &&
                          _miPlaySessions.Values.Any(s => ReferenceEquals(s.SharedAudioSession, sharedSession))
                        : _isRustMiPlayGroupActive && _miPlaySessions.Count > 0;
                    if (hasRemainingGroup)
                    {
                        _pendingMiPlayRejoins[device.Udn] = new PendingMiPlayRejoin(device, failed.ChannelRoute);
                        waitsForRediscovery = true;
                    }
                }
                if (waitsForRediscovery)
                {
                    MiPlayMemberFailed?.Invoke(this, new MiPlayMemberEventArgs(
                        device,
                        failed.ChannelRoute,
                        SystemLanguage.Select(
                            $"{device.FriendlyName} 暂时离线，其他音箱继续播放；发现它后将自动重新加入",
                            $"{device.FriendlyName} is offline. Other speakers continue, and it will rejoin when rediscovered.")));
                    RaiseStateChanged();
                    return;
                }

                throw new InvalidOperationException(SystemLanguage.Select(
                    $"{device.FriendlyName} 长时间阻塞后的五次重新加入均失败。",
                    $"All five rejoin attempts failed after {device.FriendlyName} stalled."),
                    lastFailure);
            }
            finally
            {
                lock (_sessionGate) _recoveringMiPlayMembers.Remove(device.Udn);
            }
        }
        finally
        {
            _groupGate.Release();
        }
    }

    private async Task<CastTargetResult> StartDlnaTargetInternalAsync(
        RendererDevice device,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool speakerOnly,
        AudioChannelRoute channelRoute,
        CancellationToken cancellationToken)
    {
        var startGen = Volatile.Read(ref _lifecycleGeneration);
        var targetGate = _targetStartGates.GetOrAdd(device.Udn, static _ => new SemaphoreSlim(1, 1));
        await targetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }

            var coordinator = _coordinatorFactory();
            void Handler(object? _, CastDiagnostics diagnostics) =>
                DlnaDiagnosticsChanged?.Invoke(this, new DlnaDiagnosticsEventArgs(device, diagnostics));
            coordinator.DiagnosticsChanged += Handler;
            var handle = new DlnaSessionHandle(device, coordinator, Handler, channelRoute);
            DlnaSessionHandle? replacedHandle = null;
            var committed = false;
            lock (_sessionGate)
            {
                if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _lifecycleGeneration) == startGen)
                {
                    _dlnaSessions.TryGetValue(device.Udn, out replacedHandle);
                    _dlnaSessions[device.Udn] = handle;
                    committed = true;
                }
            }
            if (!committed)
            {
                coordinator.DiagnosticsChanged -= Handler;
                await coordinator.DisposeAsync().ConfigureAwait(false);
                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }
            if (replacedHandle is not null)
            {
                try { await StopAndDisposeAsync(replacedHandle).ConfigureAwait(false); } catch { }
            }

            try
            {
                await coordinator.StartAsync(
                    device,
                    selection,
                    allowMp3Fallback,
                    speakerOnly,
                    channelRoute,
                    cancellationToken).ConfigureAwait(false);

                if (Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0)
                {
                    DlnaSessionHandle? staleHandle = null;
                    lock (_sessionGate)
                    {
                        if (_dlnaSessions.TryGetValue(device.Udn, out var current) && ReferenceEquals(current, handle))
                        {
                            _dlnaSessions.Remove(device.Udn);
                            staleHandle = current;
                        }
                    }
                    if (staleHandle is not null)
                    {
                        await StopAndDisposeAsync(staleHandle).ConfigureAwait(false);
                    }
                }
                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }
            catch (Exception ex)
            {
                DlnaSessionHandle? removedHandle = null;
                lock (_sessionGate)
                {
                    if (_dlnaSessions.TryGetValue(device.Udn, out var current) && ReferenceEquals(current, handle))
                    {
                        _dlnaSessions.Remove(device.Udn);
                        removedHandle = current;
                    }
                }
                if (removedHandle is not null)
                {
                    await StopAndDisposeAsync(removedHandle).ConfigureAwait(false);
                }
                else
                {
                    coordinator.DiagnosticsChanged -= Handler;
                    await coordinator.DisposeAsync().ConfigureAwait(false);
                }
                return new CastTargetResult(device.Udn, device.FriendlyName, ex);
            }
        }
        finally
        {
            targetGate.Release();
        }
    }

    private async Task<CastTargetResult> StartMiPlayTargetInternalAsync(
        RendererDevice device,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        AudioChannelRoute channelRoute,
        MiPlaySharedAudioSession? sharedAudioSession,
        ILocalOutputLease? preAcquiredLocalOutputLease,
        CaptureSelection? originalSelection,
        string? encoderPath,
        bool waitUntilReady,
        CancellationToken cancellationToken,
        MiPlayPairSynchronization? pairSynchronization = null,
        long? expectedGeneration = null)
    {
        var startGen = expectedGeneration ?? Volatile.Read(ref _lifecycleGeneration);
        var localOutputLease = preAcquiredLocalOutputLease;
        var targetGate = _targetStartGates.GetOrAdd(device.Udn, static _ => new SemaphoreSlim(1, 1));
        var gateAcquired = false;
        try
        {
            await targetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                if (localOutputLease is not null)
                {
                    await localOutputLease.DisposeAsync().ConfigureAwait(false);
                    localOutputLease = null;
                }
                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }

            var transmitter = _miPlayTransmitterFactory();
            void Handler(object? _, MiPlayCastDiagnostics diagnostics)
            {
                var previousState = MiPlayCastState.Idle;
                var startupInProgress = false;
                lock (_sessionGate)
                {
                    if (_miPlaySessions.TryGetValue(device.Udn, out var session))
                    {
                        previousState = session.Diagnostics.State;
                        startupInProgress = session.StartupInProgress;
                        session.Diagnostics = diagnostics;
                    }
                }
                MiPlayDiagnosticsChanged?.Invoke(this, new MiPlayDiagnosticsEventArgs(device, diagnostics));

                if (diagnostics.State == MiPlayCastState.Error &&
                    previousState != MiPlayCastState.Error &&
                    !startupInProgress &&
                    diagnostics.FailureKind == MiPlayCastFailureKind.None)
                {
                    _ = CleanupFailedMiPlaySessionAsync(device.Udn, transmitter);
                }
            }

            transmitter.DiagnosticsChanged += Handler;
            var sessionOriginalSelection = originalSelection ?? selection;
            try
            {
                if (speakerOnly && localOutputLease is null)
                {
                    localOutputLease = await _localOutputs.RouteForCastAsync(selection, cancellationToken)
                        .ConfigureAwait(false);
                    selection = localOutputLease.CaptureSelection;
                }

                var handle = new MiPlaySessionHandle(
                    device,
                    transmitter,
                    Handler,
                    sessionOriginalSelection,
                    localOutputLease,
                    channelRoute,
                    sharedAudioSession)
                {
                    StartupInProgress = waitUntilReady,
                };
                MiPlaySessionHandle? replacedHandle = null;
                var committed = false;
                lock (_sessionGate)
                {
                    if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _lifecycleGeneration) == startGen)
                    {
                        _miPlaySessions.TryGetValue(device.Udn, out replacedHandle);
                        _miPlaySessions[device.Udn] = handle;
                        committed = true;
                    }
                }
                if (!committed)
                {
                    transmitter.DiagnosticsChanged -= Handler;
                    try { await transmitter.DisposeAsync().ConfigureAwait(false); }
                    finally
                    {
                        if (localOutputLease is not null)
                        {
                            await localOutputLease.DisposeAsync().ConfigureAwait(false);
                            localOutputLease = null;
                        }
                    }
                    return new CastTargetResult(device.Udn, device.FriendlyName, null);
                }
                localOutputLease = null;
                if (replacedHandle is not null)
                {
                    try { await StopAndDisposeAsync(replacedHandle).ConfigureAwait(false); } catch { }
                }

                var request = new MiPlaySystemAudioRequest(
                    device,
                    selection,
                    encoderPath ?? MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath(),
                    channelRoute,
                    PairSynchronization: pairSynchronization,
                    sharedAudioSession,
                    PlaybackDelayMicroseconds: checked((int)timeOffset.TotalMilliseconds * 1_000));
                if (waitUntilReady)
                {
                    await transmitter.StartAsync(request, cancellationToken).ConfigureAwait(false);
                    var failedAfterReady = false;
                    string? postReadyError = null;
                    lock (_sessionGate)
                    {
                        handle.StartupInProgress = false;
                        if (Volatile.Read(ref _lifecycleGeneration) == startGen &&
                            Volatile.Read(ref _disposed) == 0 &&
                            (!transmitter.IsActive ||
                             handle.Diagnostics.State == MiPlayCastState.Error ||
                             !_miPlaySessions.TryGetValue(device.Udn, out var current) ||
                             !ReferenceEquals(current, handle)))
                        {
                            failedAfterReady = true;
                            postReadyError = handle.Diagnostics.LastError ?? transmitter.Diagnostics.LastError;
                        }
                    }
                    if (failedAfterReady)
                    {
                        throw new InvalidOperationException(
                            postReadyError ??
                            SystemLanguage.Select("音箱在连接就绪后立即断开。", "The speaker disconnected immediately after becoming ready."));
                    }
                }
                else
                {
                    await transmitter.BeginStartAsync(request, cancellationToken).ConfigureAwait(false);
                }

                if (Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0)
                {
                    MiPlaySessionHandle? staleHandle = null;
                    lock (_sessionGate)
                    {
                        if (_miPlaySessions.TryGetValue(device.Udn, out var current) &&
                            ReferenceEquals(current, handle))
                        {
                            _miPlaySessions.Remove(device.Udn);
                            staleHandle = current;
                        }
                    }
                    if (staleHandle is not null)
                    {
                        await StopAndDisposeAsync(staleHandle).ConfigureAwait(false);
                    }
                }

                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }
            catch (Exception ex)
            {
                MiPlaySessionHandle? removedHandle = null;
                lock (_sessionGate)
                {
                    if (_miPlaySessions.TryGetValue(device.Udn, out var current) &&
                        ReferenceEquals(current.Transmitter, transmitter))
                    {
                        _miPlaySessions.Remove(device.Udn);
                        removedHandle = current;
                    }
                }
                if (removedHandle is not null)
                {
                    await StopAndDisposeAsync(removedHandle).ConfigureAwait(false);
                }
                else
                {
                    transmitter.DiagnosticsChanged -= Handler;
                    try { await transmitter.DisposeAsync().ConfigureAwait(false); }
                    finally
                    {
                        if (localOutputLease is not null)
                        {
                            await localOutputLease.DisposeAsync().ConfigureAwait(false);
                            localOutputLease = null;
                        }
                    }
                }
                var surfaced = transmitter.Diagnostics.FailureKind == MiPlayCastFailureKind.ReceiverBusy
                    ? new InvalidOperationException(
                        transmitter.Diagnostics.LastError ??
                        SystemLanguage.Select("音箱被其他设备占用", "The speaker is in use by another device."),
                        ex)
                    : ex;
                return new CastTargetResult(device.Udn, device.FriendlyName, surfaced);
            }
        }
        catch (OperationCanceledException) when (!gateAcquired)
        {
            if (localOutputLease is not null)
            {
                await localOutputLease.DisposeAsync().ConfigureAwait(false);
                localOutputLease = null;
            }
            throw;
        }
        finally
        {
            if (localOutputLease is not null)
            {
                try { await localOutputLease.DisposeAsync().ConfigureAwait(false); } catch { }
                localOutputLease = null;
            }
            if (gateAcquired) targetGate.Release();
        }
    }

    private async Task CleanupFailedMiPlaySessionAsync(
        string udn,
        MiPlaySystemAudioTransmitter failedTransmitter)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            MiPlaySessionHandle? toDispose = null;
            MiPlaySharedAudioSession? orphanedSharedSession = null;
            lock (_sessionGate)
            {
                if (_miPlaySessions.TryGetValue(udn, out var current) &&
                    ReferenceEquals(current.Transmitter, failedTransmitter))
                {
                    _miPlaySessions.Remove(udn);
                    toDispose = current;
                    if (_activeMiPlaySharedSession is not null &&
                        !_miPlaySessions.Values.Any(s => ReferenceEquals(s.SharedAudioSession, _activeMiPlaySharedSession)))
                    {
                        orphanedSharedSession = _activeMiPlaySharedSession;
                        _activeMiPlaySharedSession = null;
                        _activeMiPlayGroupSelection = null;
                        _activeMiPlayGroupEncoderPath = null;
                    }
                    if (_miPlaySessions.Count == 0 && _activeMiPlaySharedSession is null)
                    {
                        _isRustMiPlayGroupActive = false;
                    }
                }
            }
            if (toDispose is not null)
            {
                await StopAndDisposeAsync(toDispose).ConfigureAwait(false);
            }
            if (orphanedSharedSession is not null)
            {
                await orphanedSharedSession.DisposeAsync().ConfigureAwait(false);
            }
            RaiseStateChanged();
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to clean up failed MiPlay session", ex);
        }
    }

    private async Task SetMiPlaySpeakerOnlyPlaybackInternalAsync(
        MiPlaySessionHandle session,
        bool enabled,
        CancellationToken cancellationToken)
    {
        if (enabled)
        {
            if (session.LocalMuteLease is not null) return;
            ILocalOutputLease? lease = null;
            try
            {
                lease = await _localOutputs.RouteForCastAsync(session.OriginalSelection, cancellationToken)
                    .ConfigureAwait(false);
                await session.Transmitter.SetCaptureSelectionAsync(lease.CaptureSelection, cancellationToken)
                    .ConfigureAwait(false);
                session.LocalMuteLease = lease;
            }
            catch
            {
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        else
        {
            if (session.LocalMuteLease is null) return;
            await session.Transmitter.SetCaptureSelectionAsync(session.OriginalSelection, cancellationToken)
                .ConfigureAwait(false);
            var lease = session.LocalMuteLease;
            session.LocalMuteLease = null;
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static List<MiPlaySessionHandle> SelectMiPlayPlaybackControls(IEnumerable<MiPlaySessionHandle> sessions)
    {
        var controls = new List<MiPlaySessionHandle>();
        var sharedSessions = new HashSet<MiPlaySharedAudioSession>(ReferenceEqualityComparer.Instance);
        foreach (var session in sessions)
        {
            if (session.Transmitter.Diagnostics.State != MiPlayCastState.Streaming) continue;
            if (session.SharedAudioSession is null || sharedSessions.Add(session.SharedAudioSession))
            {
                controls.Add(session);
            }
        }
        return controls;
    }

    private static async Task StopAndDisposeAsync(DlnaSessionHandle session)
    {
        session.Coordinator.DiagnosticsChanged -= session.Handler;
        try { await session.Coordinator.StopAsync().ConfigureAwait(false); }
        finally { await session.Coordinator.DisposeAsync().ConfigureAwait(false); }
    }

    private static async Task StopAndDisposeAsync(MiPlaySessionHandle session)
    {
        session.Transmitter.DiagnosticsChanged -= session.Handler;
        try { await session.Transmitter.StopAsync().ConfigureAwait(false); }
        finally
        {
            try { await session.Transmitter.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                var lease = session.LocalMuteLease;
                session.LocalMuteLease = null;
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, State);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAllAsync().ConfigureAwait(false);
        _targetStartGates.Clear();
        if (_ownsDiscovery) await _discovery.DisposeAsync().ConfigureAwait(false);
        if (_ownsController && _controller is IDisposable disposable) disposable.Dispose();
        _groupGate.Dispose();
    }

    private sealed record DlnaSessionHandle(
        RendererDevice Device,
        CastCoordinator Coordinator,
        EventHandler<CastDiagnostics> Handler,
        AudioChannelRoute ChannelRoute);

    private sealed class MiPlaySessionHandle(
        RendererDevice device,
        MiPlaySystemAudioTransmitter transmitter,
        EventHandler<MiPlayCastDiagnostics> handler,
        CaptureSelection originalSelection,
        ILocalOutputLease? localMuteLease,
        AudioChannelRoute channelRoute,
        MiPlaySharedAudioSession? sharedAudioSession)
    {
        public RendererDevice Device { get; } = device;
        public MiPlaySystemAudioTransmitter Transmitter { get; } = transmitter;
        public EventHandler<MiPlayCastDiagnostics> Handler { get; } = handler;
        public CaptureSelection OriginalSelection { get; set; } = originalSelection;
        public ILocalOutputLease? LocalMuteLease { get; set; } = localMuteLease;
        public AudioChannelRoute ChannelRoute { get; } = channelRoute;
        public MiPlaySharedAudioSession? SharedAudioSession { get; } = sharedAudioSession;
        public bool StartupInProgress { get; set; }
        public MiPlayCastDiagnostics Diagnostics { get; set; } = transmitter.Diagnostics;
    }

    internal bool IsLocalEndpointMutedByCast(string endpointId)
    {
        if (_localOutputs is ILocalOutputCapabilities capabilities &&
            capabilities.IsEndpointMutedByLease(endpointId))
        {
            return true;
        }
        if (IsVirtualSpeakerAvailable)
        {
            return false;
        }
        if (Volatile.Read(ref _wirelessMuteGuardCount) > 0)
        {
            return true;
        }
        lock (_sessionGate)
        {
            if (!_isSpeakerOnlyPlayback) return false;
            return _dlnaSessions.Values.Any(s => s.Coordinator.IsCasting) ||
                   _miPlaySessions.Values.Any(s => s.Transmitter.IsActive);
        }
    }

    private void ReconcileLocalDirectPassThroughAfterNetworkStart(bool networkStarted, long startGen)
    {
        lock (_sessionGate)
        {
            if (Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                return;
            }

            var hasActiveNetwork =
                _dlnaSessions.Values.Any(s => s.Coordinator.IsCasting) ||
                _miPlaySessions.Values.Any(s => s.Transmitter.IsActive);
            if (networkStarted && hasActiveNetwork)
            {
                _localSpeakerSessions.Clear();
            }
            else if (_localSpeakerSessions.Count > 0 && !hasActiveNetwork)
            {
                _activeProtocol = CastProtocol.LocalSpeaker;
            }
        }
    }

    private static bool IsLocalSpeakerDevice(RendererDevice device) =>
        device.Udn.StartsWith("local:", StringComparison.OrdinalIgnoreCase);

    private CastTargetResult StartLocalDirectPassThrough(
        RendererDevice device,
        CaptureSelection selection,
        AudioChannelRoute channelRoute,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startGen = Volatile.Read(ref _lifecycleGeneration);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new CastTargetResult(device.Udn, device.FriendlyName, new ObjectDisposedException(nameof(CastEngine)));
        }

        if (!IsLocalSpeakerDevice(device))
        {
            return new CastTargetResult(device.Udn, device.FriendlyName, new ArgumentException("Renderer is not a local speaker.", nameof(device)));
        }

        var endpointId = device.Udn["local:".Length..];
        var defaultPhysicalId = _defaultPhysicalOutputEndpointIdProvider();
        var selectionMatches = selection is CaptureSelection.SystemMix sm &&
            string.Equals(sm.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase);
        var isDefaultPhysical = !string.IsNullOrWhiteSpace(defaultPhysicalId) &&
            string.Equals(defaultPhysicalId, endpointId, StringComparison.OrdinalIgnoreCase);

        lock (_sessionGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new CastTargetResult(device.Udn, device.FriendlyName, new ObjectDisposedException(nameof(CastEngine)));
            }
            if (Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }

            var hasNetwork = _dlnaSessions.Values.Any(s => s.Coordinator.IsCasting) ||
                             _miPlaySessions.Values.Any(s => s.Transmitter.IsActive);
            if (hasNetwork)
            {
                return new CastTargetResult(
                    device.Udn,
                    device.FriendlyName,
                    new InvalidOperationException(SystemLanguage.Select(
                        "当前版本本机扬声器仅支持单独选中时零延迟直出；如需切回本机直出，请先取消勾选无线音箱。",
                        "Direct 0 ms PC speaker pass-through is only available when no wireless speaker is active. Uncheck wireless speakers first to switch back to PC output.")));
            }

            if (string.IsNullOrWhiteSpace(defaultPhysicalId))
            {
                _localSpeakerSessions.Remove(device.Udn);
                return new CastTargetResult(
                    device.Udn,
                    device.FriendlyName,
                    new InvalidOperationException(SystemLanguage.Select(
                        "当前 Windows 默认输出不是物理扬声器（或无法读取），请先将系统默认输出切回物理扬声器并刷新设备列表。",
                        "The current Windows default output is not a physical speaker (or could not be queried). Switch Windows default output back to a physical speaker and refresh.")));
            }

            var alreadyThisLocal = _localSpeakerSessions.ContainsKey(device.Udn);
            if (channelRoute != AudioChannelRoute.Stereo || !isDefaultPhysical || !selectionMatches || (!alreadyThisLocal && _localSpeakerSessions.Count > 0))
            {
                if (alreadyThisLocal)
                {
                    _localSpeakerSessions.Remove(device.Udn);
                }
                return new CastTargetResult(
                    device.Udn,
                    device.FriendlyName,
                    new InvalidOperationException(SystemLanguage.Select(
                        "本机零延迟直出仅支持当前系统默认物理扬声器（立体声输出全部声音）。",
                        "0 ms direct pass-through is only supported for the current default physical PC speaker in stereo system-audio mode.")));
            }

            if (alreadyThisLocal)
            {
                return new CastTargetResult(device.Udn, device.FriendlyName, null);
            }

            _activeProtocol = CastProtocol.LocalSpeaker;
            _localSpeakerSessions[device.Udn] = new LocalSpeakerSessionHandle(device, channelRoute);
        }

        return new CastTargetResult(device.Udn, device.FriendlyName, null);
    }

    private sealed record LocalSpeakerSessionHandle(
        RendererDevice Device,
        AudioChannelRoute ChannelRoute);

    private sealed record PendingMiPlayRejoin(
        RendererDevice Device,
        AudioChannelRoute ChannelRoute);
}
