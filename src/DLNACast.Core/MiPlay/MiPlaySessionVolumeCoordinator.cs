namespace DLNACast.Core.MiPlay;

/// <summary>
/// Coordinates off-lock receiver volume I/O, pending pre-stream volume flushing, monotonic
/// applied-sequence ordering, ordered generation-validated notifications, and single-owner
/// cooperative session teardown for <see cref="MiPlayRustSessionRunner"/>.
/// Guarantees that:
/// - Startup flush never overwrites a newer committed live volume update;
/// - A cancelled successor waiting on <c>_volumeIoGate</c> never voids a still-valid predecessor;
/// - Cancelled calls never enter native volume I/O or store stale pending values;
/// - Overlapping sessions on the same coordinator instance are rejected until prior teardown completes;
/// - Cooperative <see cref="CloseAsync"/> honors caller cancellation across lock contention, slow
///   cancellation callbacks, and teardown drain, while delegating native <c>engine.Stop()</c> /
///   <c>Dispose()</c> exclusively to the single session owner thread;
/// - Volume change notifications dispatch asynchronously in strict commit order with per-subscriber
///   generation/closing validation and exception isolation, never deadlocking the owner thread.
/// </summary>
internal sealed class MiPlaySessionVolumeCoordinator
{
    private readonly Lock _stateGate;
    private readonly SemaphoreSlim _volumeIoGate = new(1, 1);
    private readonly Lock _notifyGate = new();
    private readonly Func<EventHandler<MiPlayReceiverVolumeChangedEventArgs>?>? _getVolumeChangedHandler;
    private readonly object? _eventSender;
    private readonly Queue<(long Generation, long Sequence, int Volume)> _notifyQueue = new();

    private long _sessionGeneration;
    private SessionHandle? _currentSession;
    private object? _activeOwner;
    private Action<int>? _applyVolume;
    private bool _isStreaming;
    private int? _pendingVolume;
    private CancellationToken _pendingVolumeToken;
    private long _volumeSequence;
    private long _lastAppliedSequence;
    private long _lastNotifiedGeneration;
    private long _lastNotifiedSequence;
    private bool _notifyPumpRunning;
    private TaskCompletionSource _notifyDrained = CreateCompletedTcs();

    internal Action? OnBeforeAcquireStateGateForSetVolume { get; set; }

    public MiPlaySessionVolumeCoordinator(
        Lock stateGate,
        Func<EventHandler<MiPlayReceiverVolumeChangedEventArgs>?>? getVolumeChangedHandler = null,
        object? eventSender = null)
    {
        _stateGate = stateGate ?? throw new ArgumentNullException(nameof(stateGate));
        _getVolumeChangedHandler = getVolumeChangedHandler;
        _eventSender = eventSender;
    }

    public bool IsStreaming
    {
        get
        {
            var current = Volatile.Read(ref _currentSession);
            if (current is null || current.IsClosing)
            {
                return false;
            }
            lock (_stateGate)
            {
                return _isStreaming && ReferenceEquals(_currentSession, current) && !current.IsClosing;
            }
        }
    }

    public bool IsClosing => Volatile.Read(ref _currentSession)?.IsClosing == true;

    public bool IsClosingOrStale(long sessionGeneration)
    {
        var current = Volatile.Read(ref _currentSession);
        return current is null || current.Generation != sessionGeneration || current.IsClosing;
    }

    public bool IsGenerationActiveForNotification(long sessionGeneration)
    {
        var current = Volatile.Read(ref _currentSession);
        return current is not null && current.Generation == sessionGeneration && !current.IsClosing;
    }

    public int? PendingVolume
    {
        get
        {
            lock (_stateGate) return _pendingVolume;
        }
    }

    /// <summary>
    /// Synchronously prepares a new session generation before scheduling the background runner task.
    /// Rejects overlapping sessions while a previous session on this coordinator has not completed teardown.
    /// Optionally seeds an initial pending volume captured during the <c>Connecting</c> startup handoff.
    /// </summary>
    public (long Generation, CancellationTokenSource SessionCts, TaskCompletionSource SessionExited) PrepareSession(
        CancellationToken callerCancellationToken,
        int? initialPendingVolume = null,
        CancellationToken initialPendingVolumeToken = default)
    {
        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        var sessionExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long generation;
        try
        {
            lock (_stateGate)
            {
                if (_currentSession is not null)
                {
                    throw new InvalidOperationException("A Rust MiPlay session is already active on this runner.");
                }

                generation = ++_sessionGeneration;
                _isStreaming = false;
                _activeOwner = null;
                _applyVolume = null;
                _lastAppliedSequence = _volumeSequence;

                if (initialPendingVolume is int seedVol && !initialPendingVolumeToken.IsCancellationRequested)
                {
                    _pendingVolume = Math.Clamp(seedVol, 0, 100);
                    _pendingVolumeToken = initialPendingVolumeToken;
                    _volumeSequence++;
                }
                else
                {
                    _pendingVolume = null;
                    _pendingVolumeToken = default;
                }

                var handle = new SessionHandle(generation, sessionCts, sessionExited);
                Volatile.Write(ref _currentSession, handle);
            }
        }
        catch
        {
            sessionCts.Dispose();
            throw;
        }

        return (generation, sessionCts, sessionExited);
    }

    /// <summary>
    /// Attaches the active native engine handle for the specified session generation.
    /// Returns <c>false</c> if <see cref="CloseAsync"/> already requested teardown or a newer session superseded it.
    /// </summary>
    public bool TryAttachOwner(long sessionGeneration, object owner, Action<int> applyVolume)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(applyVolume);
        lock (_stateGate)
        {
            if (IsClosingOrStale(sessionGeneration))
            {
                return false;
            }
            _activeOwner = owner;
            _applyVolume = applyVolume;
            _isStreaming = false;
            return true;
        }
    }

    /// <summary>
    /// Atomically transitions the session into streaming and flushes any still-valid pre-stream
    /// pending volume while holding <c>_volumeIoGate</c>.
    /// </summary>
    public async Task<(bool Applied, int Volume, long Sequence, long Generation)> EnterStreamingAndFlushAsync(
        long sessionGeneration,
        object owner,
        CancellationToken sessionToken)
    {
        if (IsClosingOrStale(sessionGeneration))
        {
            throw new OperationCanceledException(sessionToken);
        }

        await _volumeIoGate.WaitAsync(sessionToken).ConfigureAwait(false);
        int? flushVolume = null;
        CancellationToken flushToken = default;
        long flushSeq = 0;
        Action<int>? applyVolume = null;
        var applied = false;
        try
        {
            lock (_stateGate)
            {
                if (IsClosingOrStale(sessionGeneration) || !ReferenceEquals(_activeOwner, owner))
                {
                    throw new OperationCanceledException(sessionToken);
                }

                _isStreaming = true;
                flushVolume = _pendingVolume;
                flushToken = _pendingVolumeToken;
                _pendingVolume = null;
                _pendingVolumeToken = default;
                if (flushVolume is not null)
                {
                    if (flushToken.IsCancellationRequested)
                    {
                        flushVolume = null;
                    }
                    else
                    {
                        flushSeq = _volumeSequence;
                        applyVolume = _applyVolume;
                    }
                }
            }

            if (flushVolume is int targetVol && applyVolume is not null)
            {
                await Task.Run(() =>
                {
                    if (sessionToken.IsCancellationRequested || flushToken.IsCancellationRequested) return;
                    lock (_stateGate)
                    {
                        if (IsClosingOrStale(sessionGeneration)
                            || !_isStreaming
                            || !ReferenceEquals(_activeOwner, owner))
                        {
                            return;
                        }
                        if (flushSeq <= _lastAppliedSequence)
                        {
                            return;
                        }
                    }
                    if (sessionToken.IsCancellationRequested
                        || flushToken.IsCancellationRequested
                        || IsClosingOrStale(sessionGeneration))
                    {
                        return;
                    }
                    applyVolume(targetVol);
                    lock (_stateGate)
                    {
                        if (_sessionGeneration == sessionGeneration && flushSeq > _lastAppliedSequence)
                        {
                            _lastAppliedSequence = flushSeq;
                        }
                    }
                    applied = true;
                    // Enqueue inside _volumeIoGate so notification FIFO order matches native apply order.
                    EnqueueNotificationIfActive(sessionGeneration, flushSeq, targetVol);
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _volumeIoGate.Release();
        }

        return (applied, flushVolume ?? 0, flushSeq, sessionGeneration);
    }

    public async Task<(bool Applied, int Volume, long Sequence, long Generation)> SetVolumeAsync(
        int volume,
        bool requireActiveOwner,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clamped = Math.Clamp(volume, 0, 100);
        object? owner;
        Action<int>? applyVolume;
        long seq;
        long generation;
        OnBeforeAcquireStateGateForSetVolume?.Invoke();
        lock (_stateGate)
        {
            // Re-check cancellation inside _stateGate so a cancellation arriving while waiting
            // for the lock never writes a stale pending volume or allocates a sequence.
            cancellationToken.ThrowIfCancellationRequested();
            var current = Volatile.Read(ref _currentSession);
            if (current is not null && current.IsClosing)
            {
                return (false, clamped, 0, _sessionGeneration);
            }
            if (_activeOwner is null)
            {
                if (requireActiveOwner)
                {
                    throw new InvalidOperationException("No active Rust MiPlay session.");
                }
                _pendingVolume = clamped;
                _pendingVolumeToken = cancellationToken;
                _volumeSequence++;
                return (false, clamped, 0, _sessionGeneration);
            }
            if (!_isStreaming)
            {
                _pendingVolume = clamped;
                _pendingVolumeToken = cancellationToken;
                _volumeSequence++;
                return (false, clamped, 0, _sessionGeneration);
            }

            owner = _activeOwner;
            applyVolume = _applyVolume;
            generation = _sessionGeneration;
            seq = ++_volumeSequence;
        }

        if (applyVolume is null)
        {
            return (false, clamped, 0, generation);
        }

        await _volumeIoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var applied = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                lock (_stateGate)
                {
                    if (IsClosingOrStale(generation)
                        || !_isStreaming
                        || !ReferenceEquals(_activeOwner, owner))
                    {
                        return;
                    }
                    // Strictly monotonic by committed sequence: out-of-order stale callers never
                    // overwrite a newer committed write, while a cancelled successor never voids
                    // a still-valid predecessor.
                    if (seq <= _lastAppliedSequence)
                    {
                        return;
                    }
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                }
                applyVolume(clamped);
                lock (_stateGate)
                {
                    if (_sessionGeneration == generation && seq > _lastAppliedSequence)
                    {
                        _lastAppliedSequence = seq;
                    }
                }
                applied = true;
                // Enqueue inside _volumeIoGate so notification FIFO order matches native apply order.
                EnqueueNotificationIfActive(generation, seq, clamped);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _volumeIoGate.Release();
        }

        if (!applied && cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return (applied, clamped, seq, generation);
    }

    /// <summary>
    /// Requests cooperative shutdown of the active session and awaits single-owner teardown,
    /// honoring <paramref name="cancellationToken"/> across lock contention, slow cancellation
    /// callbacks, and drain wait.
    /// </summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = Volatile.Read(ref _currentSession);
        if (handle is null)
        {
            return;
        }

        if (handle.TryMarkClosing())
        {
            // Trigger Cancel() asynchronously so slow CancellationToken callbacks never
            // overrun the caller's cancellationToken budget; handle isolates this generation.
            _ = Task.Run(handle.CancelSafely);
        }

        await handle.SessionExited.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void MarkStopping(long sessionGeneration)
    {
        var current = Volatile.Read(ref _currentSession);
        if (current is not null && current.Generation == sessionGeneration)
        {
            current.TryMarkClosing();
        }
        lock (_stateGate)
        {
            if (_sessionGeneration != sessionGeneration)
            {
                return;
            }
            _isStreaming = false;
        }
    }

    /// <summary>
    /// Detaches the active owner under <c>_stateGate</c> and drains any in-flight volume I/O
    /// before the owning session thread stops and disposes the native engine.
    /// </summary>
    public async Task DetachAndDrainAsync(long sessionGeneration, object? owner)
    {
        var current = Volatile.Read(ref _currentSession);
        if (current is not null && current.Generation == sessionGeneration)
        {
            current.TryMarkClosing();
        }
        lock (_stateGate)
        {
            if (_sessionGeneration == sessionGeneration)
            {
                _isStreaming = false;
                _pendingVolume = null;
                _pendingVolumeToken = default;
            }
            if (owner is not null && ReferenceEquals(_activeOwner, owner))
            {
                _activeOwner = null;
                _applyVolume = null;
            }
        }

        await _volumeIoGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _volumeIoGate.Release();
    }

    public void CompleteSession(long sessionGeneration, CancellationTokenSource sessionCts, TaskCompletionSource sessionExited)
    {
        SessionHandle? completedHandle = null;
        lock (_stateGate)
        {
            var current = _currentSession;
            if (current is not null
                && current.Generation == sessionGeneration
                && ReferenceEquals(current.SessionCts, sessionCts)
                && ReferenceEquals(current.SessionExited, sessionExited))
            {
                completedHandle = current;
                Volatile.Write(ref _currentSession, null);
                _isStreaming = false;
                _pendingVolume = null;
                _pendingVolumeToken = default;
            }
        }

        if (completedHandle is not null)
        {
            completedHandle.ReleaseOwnerDispose();
        }
        else
        {
            try { sessionCts.Dispose(); } catch { }
        }
        sessionExited.TrySetResult();
    }

    public bool TryAdvanceNotifiedSequence(long sessionGeneration, long sequence)
    {
        if (sequence <= 0 || !IsGenerationActiveForNotification(sessionGeneration))
        {
            return false;
        }
        lock (_notifyGate)
        {
            if (!IsGenerationActiveForNotification(sessionGeneration))
            {
                return false;
            }
            if (sessionGeneration < _lastNotifiedGeneration)
            {
                return false;
            }
            if (sessionGeneration == _lastNotifiedGeneration && sequence <= _lastNotifiedSequence)
            {
                return false;
            }
            _lastNotifiedGeneration = sessionGeneration;
            _lastNotifiedSequence = sequence;
            return true;
        }
    }

    internal Task WaitForNotificationsDrainedAsync(CancellationToken cancellationToken = default)
    {
        Task drained;
        lock (_notifyGate)
        {
            drained = _notifyDrained.Task;
        }
        return drained.WaitAsync(cancellationToken);
    }

    private void EnqueueNotificationIfActive(long sessionGeneration, long sequence, int volume)
    {
        if (_getVolumeChangedHandler is null || sequence <= 0)
        {
            return;
        }
        if (!IsGenerationActiveForNotification(sessionGeneration))
        {
            return;
        }

        lock (_notifyGate)
        {
            if (!IsGenerationActiveForNotification(sessionGeneration))
            {
                return;
            }
            _notifyQueue.Enqueue((sessionGeneration, sequence, volume));
            if (!_notifyPumpRunning)
            {
                _notifyPumpRunning = true;
                _notifyDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(PumpNotifications);
            }
        }
    }

    private void PumpNotifications()
    {
        while (true)
        {
            (long Generation, long Sequence, int Volume) item;
            lock (_notifyGate)
            {
                if (_notifyQueue.Count == 0)
                {
                    _notifyPumpRunning = false;
                    _notifyDrained.TrySetResult();
                    return;
                }
                item = _notifyQueue.Dequeue();
            }

            if (!IsGenerationActiveForNotification(item.Generation))
            {
                continue;
            }
            if (!TryAdvanceNotifiedSequence(item.Generation, item.Sequence))
            {
                continue;
            }

            var handler = _getVolumeChangedHandler?.Invoke();
            if (handler is null)
            {
                continue;
            }

            var args = new MiPlayReceiverVolumeChangedEventArgs(item.Volume);
            var sender = _eventSender ?? this;
            foreach (var single in handler.GetInvocationList())
            {
                if (!IsGenerationActiveForNotification(item.Generation))
                {
                    break;
                }
                try
                {
                    ((EventHandler<MiPlayReceiverVolumeChangedEventArgs>)single)(sender, args);
                }
                catch
                {
                    // Isolate individual subscriber exceptions so one failing listener neither skips
                    // subsequent listeners nor breaks volume dispatch or startup flush.
                }
            }
        }
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    private sealed class SessionHandle
    {
        private int _closing;
        private int _ctsUsers = 1; // 1 = owner's CompleteSession lifetime
        private int _disposeRequested;

        public long Generation { get; }
        public CancellationTokenSource SessionCts { get; }
        public TaskCompletionSource SessionExited { get; }

        public SessionHandle(long generation, CancellationTokenSource sessionCts, TaskCompletionSource sessionExited)
        {
            Generation = generation;
            SessionCts = sessionCts;
            SessionExited = sessionExited;
        }

        public bool IsClosing => Volatile.Read(ref _closing) != 0;

        public bool TryMarkClosing() => Interlocked.Exchange(ref _closing, 1) == 0;

        public void CancelSafely()
        {
            if (!TryAcquireCtsUser())
            {
                return;
            }
            try
            {
                SessionCts.Cancel();
            }
            catch
            {
                // Isolate ObjectDisposedException or callback AggregateException so cooperative close
                // never leaves teardown waiting on an unhandled exception.
            }
            finally
            {
                ReleaseCtsUser();
            }
        }

        public void ReleaseOwnerDispose()
        {
            if (Interlocked.Exchange(ref _disposeRequested, 1) == 0)
            {
                ReleaseCtsUser();
            }
        }

        private bool TryAcquireCtsUser()
        {
            while (true)
            {
                if (Volatile.Read(ref _disposeRequested) != 0)
                {
                    return false;
                }
                var current = Volatile.Read(ref _ctsUsers);
                if (current <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _ctsUsers, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        private void ReleaseCtsUser()
        {
            if (Interlocked.Decrement(ref _ctsUsers) == 0)
            {
                try { SessionCts.Dispose(); } catch { }
            }
        }
    }
}
