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

    private readonly Lock _sessionGate = new();
    private readonly SemaphoreSlim _groupGate = new(1, 1);
    private readonly SemaphoreSlim _timeOffsetGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _targetStartGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DlnaSessionHandle> _dlnaSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MiPlaySessionHandle> _miPlaySessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _recoveringMiPlayMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingMiPlayRejoin> _pendingMiPlayRejoins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<MiPlayRustSharedGroupSession, int> _pinnedRustGroups = new(ReferenceEqualityComparer.Instance);

    private MiPlaySharedAudioSession? _activeMiPlaySharedSession;
    private MiPlayRustSharedGroupSession? _activeRustSharedGroupSession;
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
        bool usesLegacySharedMiPlaySession = true)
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

        if (_discovery is RendererDiscoveryService concreteDiscovery)
        {
            concreteDiscovery.SetActiveMiPlayAddressPredicate(IsActiveMiPlayAddress);
        }

        if (_controller is RendererController concreteController)
        {
            concreteController.SetActiveMiPlayVolumeLookup(GetActiveMiPlayVolumeBridge);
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
        get { lock (_sessionGate) return _activeMiPlaySharedSession is not null || _activeRustSharedGroupSession is not null || _isRustMiPlayGroupActive; }
    }

    internal MiPlayRustSharedGroupSession? ActiveRustSharedGroupSession
    {
        get { lock (_sessionGate) return _activeRustSharedGroupSession; }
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
                var activeUdns = activeDlna.Concat(activeMiPlay).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var controls = SelectMiPlayPlaybackControls(_miPlaySessions.Values);
                var allPaused = controls.Count > 0 && controls.All(s => s.Transmitter.ReceiverPaused);
                return new CastEngineStateSnapshot(
                    _activeProtocol,
                    activeUdns.Length > 0,
                    _isSpeakerOnlyPlayback,
                    _miPlayTimeOffsetMilliseconds,
                    allPaused,
                    activeUdns,
                    _activeProtocol == CastProtocol.MiPlay ? $"MiPlay ({_activeCodecPreference})" : "DLNA");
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
        lock (_sessionGate)
        {
            _activeProtocol = CastProtocol.Dlna;
            _isSpeakerOnlyPlayback = speakerOnly;
        }

        var tasks = targets.Select(target =>
            StartDlnaTargetInternalAsync(target.Renderer, selection, allowMp3Fallback, speakerOnly, target.ChannelRoute, cancellationToken));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        RaiseStateChanged();
        return results;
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

        lock (_sessionGate)
        {
            _activeProtocol = protocol;
            _isSpeakerOnlyPlayback = speakerOnly;
            _miPlayTimeOffsetMilliseconds = miPlayTimeOffset.TotalMilliseconds;
            _activeCodecPreference = codecPreference;
        }

        var result = protocol == CastProtocol.MiPlay
            ? (!_usesLegacySharedMiPlaySession
                ? await StartRustSingleMiPlayTargetAsync(
                    target,
                    selection,
                    speakerOnly,
                    miPlayTimeOffset,
                    cancellationToken).ConfigureAwait(false)
                : await StartMiPlayTargetInternalAsync(
                    target.Renderer,
                    selection,
                    speakerOnly,
                    miPlayTimeOffset,
                    target.ChannelRoute,
                    sharedAudioSession: null,
                    preAcquiredLocalOutputLease: null,
                    originalSelection: selection,
                    encoderPath: null,
                    waitUntilReady: false,
                    cancellationToken).ConfigureAwait(false))
            : await StartDlnaTargetInternalAsync(
                target.Renderer,
                selection,
                allowMp3Fallback,
                speakerOnly,
                target.ChannelRoute,
                cancellationToken).ConfigureAwait(false);

        RaiseStateChanged();
        return result;
    }

    private async Task<CastTargetResult> StartRustSingleMiPlayTargetAsync(
        CastTargetRequest target,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan miPlayTimeOffset,
        CancellationToken cancellationToken)
    {
        var startGen = Volatile.Read(ref _lifecycleGeneration);
        MiPlayRustSharedGroupSession? rustGroupSession = null;
        ILocalOutputLease? preAcquiredLease = null;
        var pinnedGroup = false;
        var captureSelection = selection;
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();
        var clampedDelay = TimeSpan.FromMilliseconds(Math.Clamp(miPlayTimeOffset.TotalMilliseconds, 0, 2_000));
        var delayUs = checked((int)Math.Round(clampedDelay.TotalMilliseconds) * 1_000);

        await _groupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                return new CastTargetResult(target.Renderer.Udn, target.Renderer.FriendlyName, null);
            }

            lock (_sessionGate)
            {
                if (_activeRustSharedGroupSession is { IsDisposed: false } existing &&
                    (Equals(_activeMiPlayGroupSelection, selection) ||
                     _miPlaySessions.Values.Any(s => IsSessionRetainingRustGroup(s, existing))))
                {
                    rustGroupSession = existing;
                    PinRustGroupLocked(existing);
                    pinnedGroup = true;
                }
            }

            if (rustGroupSession is null)
            {
                if (speakerOnly)
                {
                    preAcquiredLease = await _localOutputs.RouteForCastAsync(selection, cancellationToken)
                        .ConfigureAwait(false);
                    captureSelection = preAcquiredLease.CaptureSelection;
                }

                rustGroupSession = await MiPlayRustSharedGroupSession.StartAsync(
                    _audioCatalog,
                    captureSelection,
                    encoderPath,
                    delayUs,
                    cancellationToken).ConfigureAwait(false);

                var abortedByStopAll = false;
                lock (_sessionGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
                    {
                        abortedByStopAll = true;
                    }
                    else
                    {
                        _activeRustSharedGroupSession = rustGroupSession;
                        _isRustMiPlayGroupActive = true;
                        _activeMiPlayGroupSelection = selection;
                        _activeMiPlayGroupEncoderPath = encoderPath;
                        PinRustGroupLocked(rustGroupSession);
                        pinnedGroup = true;
                    }
                }
                if (abortedByStopAll)
                {
                    await rustGroupSession.DisposeAsync().ConfigureAwait(false);
                    rustGroupSession = null;
                    if (preAcquiredLease is not null) await preAcquiredLease.DisposeAsync().ConfigureAwait(false);
                    return new CastTargetResult(target.Renderer.Udn, target.Renderer.FriendlyName, null);
                }
            }

            var leaseForStart = preAcquiredLease;
            preAcquiredLease = null;
            await SyncRustGroupTimeOffsetAsync(rustGroupSession, cancellationToken).ConfigureAwait(false);
            var result = await StartMiPlayTargetInternalAsync(
                target.Renderer,
                captureSelection,
                speakerOnly,
                clampedDelay,
                target.ChannelRoute,
                sharedAudioSession: null,
                preAcquiredLocalOutputLease: leaseForStart,
                originalSelection: selection,
                encoderPath: encoderPath,
                waitUntilReady: false,
                cancellationToken,
                rustSharedGroupSession: rustGroupSession,
                expectedLifecycleGeneration: startGen).ConfigureAwait(false);

            return result;
        }
        catch
        {
            if (preAcquiredLease is not null)
            {
                await preAcquiredLease.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            MiPlayRustSharedGroupSession? orphanedGroup = null;
            if (pinnedGroup && rustGroupSession is not null)
            {
                lock (_sessionGate)
                {
                    orphanedGroup = UnpinRustGroupAndCollectOrphanLocked(rustGroupSession);
                }
            }
            if (orphanedGroup is not null)
            {
                try { await orphanedGroup.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _groupGate.Release();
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

        lock (_sessionGate)
        {
            _activeProtocol = CastProtocol.MiPlay;
            _isSpeakerOnlyPlayback = speakerOnly;
            _miPlayTimeOffsetMilliseconds = timeOffset.TotalMilliseconds;
            _activeCodecPreference = codecPreference;
        }

        if (_usesLegacySharedMiPlaySession && targets.Count == 1)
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
                cancellationToken).ConfigureAwait(false);
            RaiseStateChanged();
            return [single];
        }

        if (!_usesLegacySharedMiPlaySession)
        {
            return await StartRustMiPlayGroupAsync(
                targets,
                selection,
                speakerOnly,
                timeOffset,
                cancellationToken).ConfigureAwait(false);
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
                captureSelection = localOutputLeases[0]!.CaptureSelection;
                if (localOutputLeases.Any(lease =>
                        lease is null || !Equals(lease.CaptureSelection, captureSelection)))
                {
                    throw new InvalidOperationException(
                        "A MiPlay stereo group must capture one common routed output.");
                }
            }

            var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();
            sharedCapture = await MiPlaySharedAudioSession.StartAsync(
                _audioCatalog,
                captureSelection,
                targets.Select(t => t.ChannelRoute).ToArray(),
                encoderPath,
                cancellationToken).ConfigureAwait(false);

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
                    cancellationToken);
                localOutputLeases[index] = null;
            }

            var results = await Task.WhenAll(startTasks).ConfigureAwait(false);
            if (results.Any(r => r.Error is not null))
            {
                await sharedCapture.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                lock (_sessionGate)
                {
                    _activeMiPlaySharedSession = sharedCapture;
                    _activeMiPlayGroupSelection = selection;
                    _activeMiPlayGroupEncoderPath = encoderPath;
                }
            }

            RaiseStateChanged();
            return results;
        }
        catch
        {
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

    private async Task<CastTargetResult[]> StartRustMiPlayGroupAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        CancellationToken cancellationToken)
    {
        var startGen = Volatile.Read(ref _lifecycleGeneration);
        var clampedDelay = TimeSpan.FromMilliseconds(Math.Clamp(timeOffset.TotalMilliseconds, 0, 2_000));
        var delayUs = checked((int)Math.Round(clampedDelay.TotalMilliseconds) * 1_000);

        await _groupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var localOutputLeases = new ILocalOutputLease?[targets.Count];
        MiPlayRustSharedGroupSession? rustGroupCapture = null;
        var pinnedGroup = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                return targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray();
            }

            var captureSelection = selection;
            if (speakerOnly)
            {
                for (var index = 0; index < targets.Count; index++)
                {
                    localOutputLeases[index] = await _localOutputs.RouteForCastAsync(selection, cancellationToken)
                        .ConfigureAwait(false);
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
            lock (_sessionGate)
            {
                if (_activeRustSharedGroupSession is { IsDisposed: false } existing &&
                    (Equals(_activeMiPlayGroupSelection, selection) ||
                     _miPlaySessions.Values.Any(s => IsSessionRetainingRustGroup(s, existing))))
                {
                    rustGroupCapture = existing;
                    encoderPath = _activeMiPlayGroupEncoderPath ?? encoderPath;
                    PinRustGroupLocked(existing);
                    pinnedGroup = true;
                }
            }

            if (rustGroupCapture is null)
            {
                rustGroupCapture = await MiPlayRustSharedGroupSession.StartAsync(
                    _audioCatalog,
                    captureSelection,
                    encoderPath,
                    delayUs,
                    cancellationToken).ConfigureAwait(false);
                var abortedEarly = false;
                lock (_sessionGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
                    {
                        abortedEarly = true;
                    }
                    else
                    {
                        _activeRustSharedGroupSession = rustGroupCapture;
                        _isRustMiPlayGroupActive = true;
                        _activeMiPlayGroupSelection = selection;
                        _activeMiPlayGroupEncoderPath = encoderPath;
                        PinRustGroupLocked(rustGroupCapture);
                        pinnedGroup = true;
                    }
                }
                if (abortedEarly)
                {
                    await rustGroupCapture.DisposeAsync().ConfigureAwait(false);
                    rustGroupCapture = null;
                    foreach (var lease in localOutputLeases)
                    {
                        if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                    }
                    return targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray();
                }
            }
            else
            {
                try
                {
                    await rustGroupCapture.SwitchCaptureAsync(captureSelection, cancellationToken).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _lifecycleGeneration) != startGen || Volatile.Read(ref _disposed) != 0)
                {
                    foreach (var lease in localOutputLeases)
                    {
                        if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                    }
                    return targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray();
                }
                await SyncRustGroupTimeOffsetAsync(rustGroupCapture, cancellationToken).ConfigureAwait(false);
            }

            var groupSync = targets.Count > 1 ? new MiPlayPairSynchronization(targets.Count) : null;
            var rustStartTasks = new Task<CastTargetResult>[targets.Count];
            for (var index = 0; index < targets.Count; index++)
            {
                rustStartTasks[index] = StartMiPlayTargetInternalAsync(
                    targets[index].Renderer,
                    captureSelection,
                    speakerOnly,
                    clampedDelay,
                    targets[index].ChannelRoute,
                    sharedAudioSession: null,
                    preAcquiredLocalOutputLease: localOutputLeases[index],
                    originalSelection: selection,
                    encoderPath: encoderPath,
                    waitUntilReady: true,
                    cancellationToken,
                    pairSynchronization: groupSync,
                    rustSharedGroupSession: rustGroupCapture,
                    expectedLifecycleGeneration: startGen);
                localOutputLeases[index] = null;
            }

            var rustResults = await Task.WhenAll(rustStartTasks).ConfigureAwait(false);
            var firstFailure = rustResults.FirstOrDefault(r => r.Error is not null)?.Error;
            var aborted = Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen;
            if (firstFailure is not null || aborted)
            {
                if (firstFailure is not null) groupSync?.Break(firstFailure);
                await Task.WhenAll(targets.Select(t => StopTargetAsync(t.Renderer.Udn))).ConfigureAwait(false);
            }
            else
            {
                var commitAborted = false;
                lock (_sessionGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
                    {
                        commitAborted = true;
                    }
                    else
                    {
                        _activeRustSharedGroupSession = rustGroupCapture;
                        _isRustMiPlayGroupActive = true;
                        _activeMiPlayGroupSelection = selection;
                        _activeMiPlayGroupEncoderPath = encoderPath;
                    }
                }
                if (commitAborted)
                {
                    await Task.WhenAll(targets.Select(t => StopTargetAsync(t.Renderer.Udn))).ConfigureAwait(false);
                }
                else
                {
                    await SyncRustGroupTimeOffsetAsync(rustGroupCapture, cancellationToken).ConfigureAwait(false);
                }
            }

            RaiseStateChanged();
            return rustResults;
        }
        catch
        {
            foreach (var lease in localOutputLeases)
            {
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            MiPlayRustSharedGroupSession? orphanedGroup = null;
            if (pinnedGroup && rustGroupCapture is not null)
            {
                lock (_sessionGate)
                {
                    orphanedGroup = UnpinRustGroupAndCollectOrphanLocked(rustGroupCapture);
                }
            }
            if (orphanedGroup is not null)
            {
                try { await orphanedGroup.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _groupGate.Release();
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

        await _groupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await UpdateMiPlayGroupLockedAsync(
                targets,
                selection,
                speakerOnly,
                timeOffset,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _groupGate.Release();
        }
    }

    private async Task<CastTargetResult[]> UpdateMiPlayGroupLockedAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        CancellationToken cancellationToken)
    {
        var startGen = Volatile.Read(ref _lifecycleGeneration);
        MiPlaySharedAudioSession? sharedSession;
        MiPlayRustSharedGroupSession? rustGroupSession;
        bool isRustGroup;
        MiPlaySessionHandle[] current;
        string? encoderPath;
        var pinnedGroup = false;
        lock (_sessionGate)
        {
            sharedSession = _activeMiPlaySharedSession;
            rustGroupSession = _activeRustSharedGroupSession;
            isRustGroup = _isRustMiPlayGroupActive;
            if (sharedSession is null && rustGroupSession is null && !isRustGroup)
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
            if (rustGroupSession is { IsDisposed: false })
            {
                PinRustGroupLocked(rustGroupSession);
                pinnedGroup = true;
            }
        }

        try
        {
        if (encoderPath is null)
        {
            throw new InvalidOperationException("The active MiPlay group does not have an encoder path.");
        }

        if (rustGroupSession is { IsDisposed: false } &&
            targets.Count > 0 &&
            Volatile.Read(ref _lifecycleGeneration) == startGen)
        {
            await SyncRustGroupTimeOffsetAsync(rustGroupSession, cancellationToken).ConfigureAwait(false);
        }

        var targetsByUdn = targets.ToDictionary(t => t.Renderer.Udn, StringComparer.OrdinalIgnoreCase);
        var currentByUdn = current.ToDictionary(s => s.Device.Udn, StringComparer.OrdinalIgnoreCase);
        var pureDepartures = current.Where(s => !targetsByUdn.ContainsKey(s.Device.Udn)).ToList();
        var results = new List<CastTargetResult>();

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
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                return false;
            }
            var result = await StartMiPlayTargetInternalAsync(
                target.Renderer,
                selection,
                speakerOnly,
                TimeSpan.FromMilliseconds(Math.Clamp(timeOffset.TotalMilliseconds, 0, 2_000)),
                target.ChannelRoute,
                sharedAudioSession: sharedSession,
                preAcquiredLocalOutputLease: null,
                originalSelection: selection,
                encoderPath: encoderPath,
                waitUntilReady: true,
                cancellationToken,
                rustSharedGroupSession: rustGroupSession,
                expectedLifecycleGeneration: startGen).ConfigureAwait(false);
            results.Add(result);
            if (result.Error is not null) return false;
            lock (_sessionGate)
            {
                if (Volatile.Read(ref _lifecycleGeneration) != startGen ||
                    !_miPlaySessions.TryGetValue(target.Renderer.Udn, out var added))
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
            if (currentByUdn.Count >= 63)
            {
                var slot = pureDepartures.FirstOrDefault() ??
                    throw new InvalidOperationException(
                        "The active MiPlay group has no membership slot for a new receiver.");
                await RemoveMemberAsync(slot).ConfigureAwait(false);
            }
            if (!await AddMemberAsync(target).ConfigureAwait(false))
            {
                RaiseStateChanged();
                return [.. results];
            }
        }

        foreach (var target in targets)
        {
            if (!currentByUdn.TryGetValue(target.Renderer.Udn, out var existing) ||
                existing.ChannelRoute == target.ChannelRoute)
            {
                continue;
            }
            await RemoveMemberAsync(existing).ConfigureAwait(false);
            if (!await AddMemberAsync(target).ConfigureAwait(false))
            {
                RaiseStateChanged();
                return [.. results];
            }
        }

        foreach (var departed in pureDepartures.ToArray())
        {
            await RemoveMemberAsync(departed).ConfigureAwait(false);
        }

        RaiseStateChanged();
        return results.Count == 0
            ? targets.Select(t => new CastTargetResult(t.Renderer.Udn, t.Renderer.FriendlyName, null)).ToArray()
            : [.. results];
        }
        finally
        {
            MiPlayRustSharedGroupSession? orphanedGroup = null;
            if (pinnedGroup && rustGroupSession is not null)
            {
                lock (_sessionGate)
                {
                    orphanedGroup = UnpinRustGroupAndCollectOrphanLocked(rustGroupSession);
                }
            }
            if (orphanedGroup is not null)
            {
                try { await orphanedGroup.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    public async Task StopTargetAsync(string udn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udn);
        DlnaSessionHandle? dlnaSession;
        MiPlaySessionHandle? miPlaySession;
        MiPlaySharedAudioSession? orphanedSharedSession = null;
        MiPlayRustSharedGroupSession? orphanedRustGroupSession = null;
        lock (_sessionGate)
        {
            _dlnaSessions.Remove(udn, out dlnaSession);
            _miPlaySessions.Remove(udn, out miPlaySession);
            _pendingMiPlayRejoins.Remove(udn);
            if (_activeMiPlaySharedSession is not null &&
                !_miPlaySessions.Values.Any(s => ReferenceEquals(s.SharedAudioSession, _activeMiPlaySharedSession)))
            {
                orphanedSharedSession = _activeMiPlaySharedSession;
                _activeMiPlaySharedSession = null;
                _activeMiPlayGroupSelection = null;
                _activeMiPlayGroupEncoderPath = null;
            }
            if (_activeRustSharedGroupSession is not null &&
                !IsRustGroupRetainedLocked(_activeRustSharedGroupSession))
            {
                orphanedRustGroupSession = _activeRustSharedGroupSession;
                _activeRustSharedGroupSession = null;
                _activeMiPlayGroupSelection = null;
                _activeMiPlayGroupEncoderPath = null;
            }
            if (_miPlaySessions.Count == 0 && _activeMiPlaySharedSession is null && _activeRustSharedGroupSession is null)
            {
                _isRustMiPlayGroupActive = false;
            }
        }

        var tasks = new List<Task>(2);
        if (dlnaSession is not null) tasks.Add(StopAndDisposeAsync(dlnaSession));
        if (miPlaySession is not null) tasks.Add(StopAndDisposeAsync(miPlaySession));
        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (orphanedSharedSession is not null)
        {
            await orphanedSharedSession.DisposeAsync().ConfigureAwait(false);
        }
        if (orphanedRustGroupSession is not null)
        {
            await orphanedRustGroupSession.DisposeAsync().ConfigureAwait(false);
        }
        RaiseStateChanged();
    }

    public async Task StopAllAsync()
    {
        Interlocked.Increment(ref _lifecycleGeneration);
        DlnaSessionHandle[] dlnaSessions;
        MiPlaySessionHandle[] miPlaySessions;
        MiPlaySharedAudioSession? sharedSession;
        MiPlayRustSharedGroupSession? rustGroupSession;
        lock (_sessionGate)
        {
            dlnaSessions = [.. _dlnaSessions.Values];
            miPlaySessions = [.. _miPlaySessions.Values];
            sharedSession = _activeMiPlaySharedSession;
            rustGroupSession = _activeRustSharedGroupSession;
            _dlnaSessions.Clear();
            _miPlaySessions.Clear();
            _recoveringMiPlayMembers.Clear();
            _pendingMiPlayRejoins.Clear();
            _activeMiPlaySharedSession = null;
            _activeRustSharedGroupSession = null;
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
        if (rustGroupSession is not null)
        {
            await rustGroupSession.DisposeAsync().ConfigureAwait(false);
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
        CaptureSelection? previousGroupSelection = null;
        var groupSelectionUpdated = false;
        try
        {
            DlnaSessionHandle[] dlnaSessions;
            MiPlaySessionHandle[] miPlaySessions;
            lock (_sessionGate)
            {
                dlnaSessions = [.. _dlnaSessions.Values];
                miPlaySessions = [.. _miPlaySessions.Values];
                previousGroupSelection = _activeMiPlayGroupSelection;
            }

            var captureSelection = nextSelection;
            if (speakerOnly)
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
                    groupSelectionUpdated = true;
                }
            }
            RaiseStateChanged();
        }
        catch
        {
            if (groupSelectionUpdated)
            {
                lock (_sessionGate) _activeMiPlayGroupSelection = previousGroupSelection;
            }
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
        lock (_sessionGate)
        {
            _miPlayTimeOffsetMilliseconds = clampedMs;
        }

        await _timeOffsetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            double effectiveMs;
            MiPlaySessionHandle[] allSessions;
            MiPlaySessionHandle[] activeSessions;
            MiPlayRustSharedGroupSession? activeRustGroup;
            lock (_sessionGate)
            {
                effectiveMs = Math.Clamp(_miPlayTimeOffsetMilliseconds, 0, 2_000);
                activeRustGroup = _activeRustSharedGroupSession is { IsDisposed: false } g ? g : null;
                allSessions = [.. _miPlaySessions.Values];
                activeSessions = allSessions
                    .Where(s => s.Transmitter.IsActive)
                    .ToArray();
            }

            var clamped = TimeSpan.FromMilliseconds(effectiveMs);
            var updatedRustGroup = false;
            if (activeRustGroup is not null &&
                (allSessions.Length == 0 || allSessions.Any(s => IsSessionRetainingRustGroup(s, activeRustGroup))))
            {
                updatedRustGroup = true;
                try
                {
                    await activeRustGroup.SetPlaybackDelayAsync(clamped, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Error(
                        $"Failed to update shared Rust MiPlay TIME_OFFSET to {effectiveMs:0} ms",
                        ex);
                }
            }

            var standaloneSessions = updatedRustGroup && activeRustGroup is not null
                ? activeSessions.Where(s => !IsSessionInRustGroup(s, activeRustGroup)).ToArray()
                : activeSessions;

            if (standaloneSessions.Length > 0)
            {
                await Task.WhenAll(standaloneSessions.Select(async session =>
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
                            $"Failed to update MiPlay TIME_OFFSET to {effectiveMs:0} ms on {session.Device.FriendlyName}",
                            ex);
                    }
                })).ConfigureAwait(false);
            }
        }
        finally
        {
            _timeOffsetGate.Release();
        }
        RaiseStateChanged();
    }

    private async Task SyncRustGroupTimeOffsetAsync(
        MiPlayRustSharedGroupSession? rustGroupSession,
        CancellationToken cancellationToken)
    {
        if (rustGroupSession is null || rustGroupSession.IsDisposed) return;
        await _timeOffsetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            double effectiveMs;
            lock (_sessionGate)
            {
                if (!ReferenceEquals(_activeRustSharedGroupSession, rustGroupSession) || rustGroupSession.IsDisposed)
                {
                    return;
                }
                effectiveMs = Math.Clamp(_miPlayTimeOffsetMilliseconds, 0, 2_000);
            }
            var expectedUs = checked((int)Math.Round(effectiveMs) * 1_000);
            if (rustGroupSession.PlaybackDelayMicroseconds != expectedUs)
            {
                try
                {
                    await rustGroupSession.SetPlaybackDelayAsync(
                        TimeSpan.FromMilliseconds(effectiveMs),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
        finally
        {
            _timeOffsetGate.Release();
        }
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
                   (_miPlaySessions.TryGetValue(udn, out var miPlay) && miPlay.Transmitter.IsActive);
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
                   _miPlaySessions.Values.Count(s => s.Transmitter.IsActive);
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
            var rejoinGen = Volatile.Read(ref _lifecycleGeneration);
            MiPlaySharedAudioSession? sharedSession;
            MiPlayRustSharedGroupSession? rustGroupSession;
            bool isRustGroup;
            CaptureSelection? selection;
            string? encoderPath;
            double offsetMs;
            bool speakerOnly;
            lock (_sessionGate)
            {
                if (!_pendingMiPlayRejoins.ContainsKey(device.Udn)) return false;
                sharedSession = _activeMiPlaySharedSession;
                rustGroupSession = _activeRustSharedGroupSession;
                isRustGroup = _isRustMiPlayGroupActive;
                selection = _activeMiPlayGroupSelection;
                encoderPath = _activeMiPlayGroupEncoderPath;
                offsetMs = _miPlayTimeOffsetMilliseconds;
                speakerOnly = _isSpeakerOnlyPlayback;
            }

            if ((sharedSession is null && rustGroupSession is null && !isRustGroup) || selection is null || encoderPath is null)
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
                cancellationToken,
                rustSharedGroupSession: rustGroupSession,
                expectedLifecycleGeneration: rejoinGen).ConfigureAwait(false);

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
            var recoveryGen = Volatile.Read(ref _lifecycleGeneration);
            MiPlaySessionHandle? failed;
            MiPlaySharedAudioSession? sharedSession;
            MiPlayRustSharedGroupSession? rustGroupSession;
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
                rustGroupSession = failed.RustSharedGroupSession ?? _activeRustSharedGroupSession;
                isRustGroup = _isRustMiPlayGroupActive;
                selection = _activeMiPlayGroupSelection;
                encoderPath = _activeMiPlayGroupEncoderPath;
                offsetMs = _miPlayTimeOffsetMilliseconds;
                speakerOnly = _isSpeakerOnlyPlayback;
            }

            try
            {
                await StopAndDisposeAsync(failed).ConfigureAwait(false);
                if ((sharedSession is null && rustGroupSession is null && !isRustGroup) || selection is null || encoderPath is null)
                {
                    throw new InvalidOperationException(
                        "The stalled MiPlay receiver is not part of a recoverable shared group.");
                }

                Exception? lastFailure = null;
                foreach (var delayMs in new[] { 500, 1_000, 2_000, 3_000, 5_000 })
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    if (Volatile.Read(ref _lifecycleGeneration) != recoveryGen ||
                        !isStillAssigned(device, failed.ChannelRoute))
                    {
                        return;
                    }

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
                        cancellationToken,
                        rustSharedGroupSession: rustGroupSession,
                        expectedLifecycleGeneration: recoveryGen).ConfigureAwait(false);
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
                    var hasRemainingGroup = Volatile.Read(ref _lifecycleGeneration) == recoveryGen &&
                        (sharedSession is not null
                            ? ReferenceEquals(_activeMiPlaySharedSession, sharedSession) &&
                              _miPlaySessions.Values.Any(s => ReferenceEquals(s.SharedAudioSession, sharedSession))
                            : _isRustMiPlayGroupActive && _miPlaySessions.Count > 0);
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
                MiPlaySharedAudioSession? orphanedShared = null;
                MiPlayRustSharedGroupSession? orphanedRustGroup = null;
                lock (_sessionGate)
                {
                    _recoveringMiPlayMembers.Remove(device.Udn);
                    if (Volatile.Read(ref _lifecycleGeneration) == recoveryGen &&
                        _recoveringMiPlayMembers.Count == 0)
                    {
                        if (sharedSession is not null &&
                            ReferenceEquals(_activeMiPlaySharedSession, sharedSession) &&
                            !_miPlaySessions.Values.Any(s => ReferenceEquals(s.SharedAudioSession, sharedSession)))
                        {
                            orphanedShared = _activeMiPlaySharedSession;
                            _activeMiPlaySharedSession = null;
                            _activeMiPlayGroupSelection = null;
                            _activeMiPlayGroupEncoderPath = null;
                            _pendingMiPlayRejoins.Clear();
                        }
                        if (rustGroupSession is not null &&
                            ReferenceEquals(_activeRustSharedGroupSession, rustGroupSession) &&
                            !_miPlaySessions.Values.Any(s => IsSessionRetainingRustGroup(s, rustGroupSession)))
                        {
                            orphanedRustGroup = _activeRustSharedGroupSession;
                            _activeRustSharedGroupSession = null;
                            if (_miPlaySessions.Count == 0)
                            {
                                _isRustMiPlayGroupActive = false;
                                _activeMiPlayGroupSelection = null;
                                _activeMiPlayGroupEncoderPath = null;
                                _pendingMiPlayRejoins.Clear();
                            }
                        }
                    }
                }
                if (orphanedShared is not null)
                {
                    try { await orphanedShared.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (orphanedRustGroup is not null)
                {
                    try { await orphanedRustGroup.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (Volatile.Read(ref _disposed) == 0)
                {
                    RaiseStateChanged();
                }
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
        MiPlayRustSharedGroupSession? rustSharedGroupSession = null,
        long? expectedLifecycleGeneration = null)
    {
        var startGen = expectedLifecycleGeneration ?? Volatile.Read(ref _lifecycleGeneration);
        var localOutputLease = preAcquiredLocalOutputLease;
        var targetGate = _targetStartGates.GetOrAdd(device.Udn, static _ => new SemaphoreSlim(1, 1));
        var gateAcquired = false;
        try
        {
            await targetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lifecycleGeneration) != startGen)
            {
                pairSynchronization?.Break(new OperationCanceledException("MiPlay group start was aborted."));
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
            MiPlaySessionHandle? committedHandle = null;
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
                    sharedAudioSession,
                    rustSharedGroupSession)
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
                    pairSynchronization?.Break(new OperationCanceledException("MiPlay group start was aborted."));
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
                committedHandle = handle;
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
                    PlaybackDelayMicroseconds: checked((int)Math.Round(Math.Clamp(timeOffset.TotalMilliseconds, 0, 2_000)) * 1_000),
                    RustSharedGroupSession: rustSharedGroupSession);
                if (waitUntilReady)
                {
                    await transmitter.StartAsync(request, cancellationToken).ConfigureAwait(false);
                    lock (_sessionGate) handle.StartupInProgress = false;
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
                pairSynchronization?.Break(ex);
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
                else if (committedHandle is not null)
                {
                    await StopAndDisposeAsync(committedHandle).ConfigureAwait(false);
                    if (ex is ObjectDisposedException or OperationCanceledException)
                    {
                        return new CastTargetResult(device.Udn, device.FriendlyName, null);
                    }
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
        catch (OperationCanceledException ex) when (!gateAcquired)
        {
            pairSynchronization?.Break(ex);
            if (localOutputLease is not null)
            {
                await localOutputLease.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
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
            MiPlayRustSharedGroupSession? orphanedRustGroupSession = null;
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
                    if (_activeRustSharedGroupSession is not null &&
                        !IsRustGroupRetainedLocked(_activeRustSharedGroupSession))
                    {
                        orphanedRustGroupSession = _activeRustSharedGroupSession;
                        _activeRustSharedGroupSession = null;
                        _activeMiPlayGroupSelection = null;
                        _activeMiPlayGroupEncoderPath = null;
                    }
                    if (_miPlaySessions.Count == 0 && _activeMiPlaySharedSession is null && _activeRustSharedGroupSession is null)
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
            if (orphanedRustGroupSession is not null)
            {
                await orphanedRustGroupSession.DisposeAsync().ConfigureAwait(false);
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

    private void PinRustGroupLocked(MiPlayRustSharedGroupSession group)
    {
        _pinnedRustGroups.TryGetValue(group, out var count);
        _pinnedRustGroups[group] = count + 1;
    }

    private MiPlayRustSharedGroupSession? UnpinRustGroupAndCollectOrphanLocked(MiPlayRustSharedGroupSession group)
    {
        if (_pinnedRustGroups.TryGetValue(group, out var count))
        {
            if (count <= 1) _pinnedRustGroups.Remove(group);
            else _pinnedRustGroups[group] = count - 1;
        }
        if (IsRustGroupRetainedLocked(group))
        {
            return null;
        }
        if (ReferenceEquals(_activeRustSharedGroupSession, group))
        {
            _activeRustSharedGroupSession = null;
            if (_miPlaySessions.Count == 0 && _activeMiPlaySharedSession is null)
            {
                _isRustMiPlayGroupActive = false;
                _activeMiPlayGroupSelection = null;
                _activeMiPlayGroupEncoderPath = null;
            }
        }
        return group.IsDisposed ? null : group;
    }

    private bool IsRustGroupRetainedLocked(MiPlayRustSharedGroupSession group) =>
        (_pinnedRustGroups.TryGetValue(group, out var pins) && pins > 0) ||
        _miPlaySessions.Values.Any(s => IsSessionRetainingRustGroup(s, group));

    private static bool IsSessionInRustGroup(MiPlaySessionHandle session, MiPlayRustSharedGroupSession group) =>
        session.Transmitter.ReportsRustGroupMembership
            ? ReferenceEquals(session.Transmitter.AttachedRustGroupSession, group)
            : ReferenceEquals(session.RustSharedGroupSession, group);

    /// <summary>
    /// Resource-retention check: a session still connecting/handshaking holds ownership of
    /// its requested <see cref="MiPlayRustSharedGroupSession"/> until negotiation completes
    /// (preventing a concurrent StopTargetAsync on another speaker from prematurely disposing
    /// the group while RTSP handshake is still in progress).
    /// </summary>
    private static bool IsSessionRetainingRustGroup(MiPlaySessionHandle session, MiPlayRustSharedGroupSession group) =>
        session.Transmitter.Diagnostics.State == MiPlayCastState.Streaming
            ? IsSessionInRustGroup(session, group)
            : ReferenceEquals(session.RustSharedGroupSession, group);

    private static List<MiPlaySessionHandle> SelectMiPlayPlaybackControls(IEnumerable<MiPlaySessionHandle> sessions)
    {
        var controls = new List<MiPlaySessionHandle>();
        var sharedSessions = new HashSet<MiPlaySharedAudioSession>(ReferenceEqualityComparer.Instance);
        var rustGroupSessions = new HashSet<MiPlayRustSharedGroupSession>(ReferenceEqualityComparer.Instance);
        foreach (var session in sessions)
        {
            if (session.Transmitter.Diagnostics.State != MiPlayCastState.Streaming) continue;
            if (session.SharedAudioSession is not null)
            {
                if (sharedSessions.Add(session.SharedAudioSession))
                {
                    controls.Add(session);
                }
            }
            else if (session.RustSharedGroupSession is { } reqGroup && IsSessionInRustGroup(session, reqGroup))
            {
                if (rustGroupSessions.Add(reqGroup))
                {
                    controls.Add(session);
                }
            }
            else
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
        if (!session.TryBeginDispose()) return;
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
        _timeOffsetGate.Dispose();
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
        MiPlaySharedAudioSession? sharedAudioSession,
        MiPlayRustSharedGroupSession? rustSharedGroupSession = null)
    {
        public RendererDevice Device { get; } = device;
        public MiPlaySystemAudioTransmitter Transmitter { get; } = transmitter;
        public EventHandler<MiPlayCastDiagnostics> Handler { get; } = handler;
        public CaptureSelection OriginalSelection { get; set; } = originalSelection;
        public ILocalOutputLease? LocalMuteLease { get; set; } = localMuteLease;
        public AudioChannelRoute ChannelRoute { get; } = channelRoute;
        public MiPlaySharedAudioSession? SharedAudioSession { get; } = sharedAudioSession;
        public MiPlayRustSharedGroupSession? RustSharedGroupSession { get; } = rustSharedGroupSession;
        public bool StartupInProgress { get; set; }
        public MiPlayCastDiagnostics Diagnostics { get; set; } = transmitter.Diagnostics;
        private int _disposed;
        public bool TryBeginDispose() => Interlocked.Exchange(ref _disposed, 1) == 0;
    }

    private sealed record PendingMiPlayRejoin(
        RendererDevice Device,
        AudioChannelRoute ChannelRoute);
}
