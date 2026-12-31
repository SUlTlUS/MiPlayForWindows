namespace DLNACast.Core.Audio;

/// <summary>
/// Passive, non-blocking consumer of sample-indexed 48 kHz stereo PCM frames
/// fanned out from a single shared audio capture source (e.g. MiPlaySharedPcmCaptureHub).
/// Implementations MUST return quickly without blocking or throwing.
/// </summary>
public interface ISharedPcmSink
{
    void OnSharedPcmFrame(
        long sampleIndex,
        ReadOnlySpan<byte> pcm16StereoBytes,
        bool isSilence,
        ulong captureMonotonicMicroseconds);

    void OnSharedPlaybackPausedChanged(bool isPaused);

    void OnSharedSourceReset();
}

/// <summary>
/// Copy-on-write, exception-isolated fan-out hub that shares a single captured
/// 48 kHz stereo PCM stream with zero-backpressure local sinks (such as a synced
/// local PC speaker) while preserving exact sample indices across all consumers.
/// Retains a ~3.2 s circular history window and serializes replay -> live handoff per
/// subscription so late-attached sinks never observe out-of-order frames, stale pause
/// states, or post-dispose callbacks (without ever holding the hub lock during callbacks).
/// </summary>
public sealed class SharedPcmTapHub
{
    internal const int HistoryFrameCapacity = 300; // 300 * 10.667 ms = 3.20 seconds

    private readonly Lock _gate = new();
    private readonly RetainedFrame[] _history = new RetainedFrame[HistoryFrameCapacity];
    private int _historyWritePos;
    private int _historyCount;
    private SinkSubscription[] _subscriptions = [];
    private long _publishedFrameCount;
    private long _latestSampleIndex;
    private volatile bool _isPaused;

    private readonly record struct RetainedFrame(
        long SampleIndex,
        byte[] PcmBytes,
        bool IsSilence,
        ulong CaptureMonotonicMicroseconds);

    private readonly record struct QueuedEvent(
        EventKind Kind,
        RetainedFrame Frame,
        bool Paused);

    private enum EventKind
    {
        Frame,
        PausedChanged,
        SourceReset,
    }

    public long PublishedFrameCount => Interlocked.Read(ref _publishedFrameCount);
    public long LatestSampleIndex => Interlocked.Read(ref _latestSampleIndex);
    public bool IsPaused => _isPaused;

    public int SinkCount
    {
        get
        {
            lock (_gate) return _subscriptions.Length;
        }
    }

    public IDisposable Attach(ISharedPcmSink sink, bool replayHistory = true)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var subscription = new SinkSubscription(this, sink);
        RetainedFrame[]? replay = null;
        bool snapshotPaused;

        lock (_gate)
        {
            foreach (var existing in _subscriptions)
            {
                if (ReferenceEquals(existing.Sink, sink))
                {
                    return new NoOpDisposable();
                }
            }

            if (replayHistory && _historyCount > 0)
            {
                replay = new RetainedFrame[_historyCount];
                var oldest = (_historyWritePos - _historyCount + HistoryFrameCapacity) % HistoryFrameCapacity;
                for (var i = 0; i < _historyCount; i++)
                {
                    replay[i] = _history[(oldest + i) % HistoryFrameCapacity];
                }
            }
            snapshotPaused = _isPaused;
            _subscriptions = [.. _subscriptions, subscription];
        }

        subscription.DeliverInitialReplayAndGoLive(replay, snapshotPaused);
        return subscription;
    }

    public void PublishFrame(
        long sampleIndex,
        ReadOnlySpan<byte> pcm16StereoBytes,
        bool isSilence,
        ulong captureMonotonicMicroseconds)
    {
        Interlocked.Exchange(ref _latestSampleIndex, sampleIndex);
        Interlocked.Increment(ref _publishedFrameCount);

        var retained = new RetainedFrame(
            sampleIndex,
            pcm16StereoBytes.ToArray(),
            isSilence,
            captureMonotonicMicroseconds);
        SinkSubscription[] snapshot;
        lock (_gate)
        {
            _history[_historyWritePos] = retained;
            _historyWritePos = (_historyWritePos + 1) % HistoryFrameCapacity;
            if (_historyCount < HistoryFrameCapacity) _historyCount++;
            snapshot = _subscriptions;
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].DeliverLiveFrame(retained);
        }
    }

    public void PublishPausedChanged(bool isPaused)
    {
        SinkSubscription[] snapshot;
        lock (_gate)
        {
            _isPaused = isPaused;
            snapshot = _subscriptions;
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].DeliverLivePausedChanged(isPaused);
        }
    }

    public void PublishSourceReset()
    {
        SinkSubscription[] snapshot;
        lock (_gate)
        {
            _isPaused = false;
            _historyWritePos = 0;
            _historyCount = 0;
            snapshot = _subscriptions;
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].DeliverLiveSourceReset();
        }
    }

    private void Detach(SinkSubscription subscription)
    {
        lock (_gate)
        {
            var idx = Array.IndexOf(_subscriptions, subscription);
            if (idx < 0) return;
            if (_subscriptions.Length == 1)
            {
                _subscriptions = [];
                return;
            }
            var next = new SinkSubscription[_subscriptions.Length - 1];
            if (idx > 0) Array.Copy(_subscriptions, 0, next, 0, idx);
            if (idx < _subscriptions.Length - 1) Array.Copy(_subscriptions, idx + 1, next, idx, _subscriptions.Length - idx - 1);
            _subscriptions = next;
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class SinkSubscription(SharedPcmTapHub hub, ISharedPcmSink sink) : IDisposable
    {
        private readonly Lock _stateGate = new();
        private readonly Lock _deliveryGate = new();
        private readonly Queue<QueuedEvent> _pendingDuringReplay = new();
        private bool _replaying = true;
        private bool _disposed;
        private long _lastDeliveredSampleIndex = -1;

        public ISharedPcmSink Sink { get; } = sink;

        public void DeliverInitialReplayAndGoLive(RetainedFrame[]? replay, bool snapshotPaused)
        {
            lock (_deliveryGate)
            {
                if (IsDisposedFast()) return;

                if (replay is not null)
                {
                    for (var i = 0; i < replay.Length; i++)
                    {
                        if (IsDisposedFast()) return;
                        var f = replay[i];
                        if (f.SampleIndex > _lastDeliveredSampleIndex)
                        {
                            InvokeFrameSafe(f);
                            _lastDeliveredSampleIndex = f.SampleIndex;
                        }
                    }
                }

                if (snapshotPaused && !IsDisposedFast())
                {
                    InvokePausedSafe(true);
                }

                while (true)
                {
                    QueuedEvent next;
                    lock (_stateGate)
                    {
                        if (_disposed)
                        {
                            _pendingDuringReplay.Clear();
                            _replaying = false;
                            return;
                        }
                        if (_pendingDuringReplay.Count == 0)
                        {
                            _replaying = false;
                            return;
                        }
                        next = _pendingDuringReplay.Dequeue();
                    }
                    ApplyEventDeliveryLocked(next);
                }
            }
        }

        public void DeliverLiveFrame(RetainedFrame frame) =>
            EnqueueOrDeliverLive(new QueuedEvent(EventKind.Frame, frame, Paused: false));

        public void DeliverLivePausedChanged(bool isPaused) =>
            EnqueueOrDeliverLive(new QueuedEvent(EventKind.PausedChanged, default, isPaused));

        public void DeliverLiveSourceReset() =>
            EnqueueOrDeliverLive(new QueuedEvent(EventKind.SourceReset, default, Paused: false));

        private void EnqueueOrDeliverLive(QueuedEvent ev)
        {
            lock (_stateGate)
            {
                if (_disposed) return;
                if (_replaying)
                {
                    _pendingDuringReplay.Enqueue(ev);
                    return;
                }
            }

            lock (_deliveryGate)
            {
                if (IsDisposedFast()) return;
                ApplyEventDeliveryLocked(ev);
            }
        }

        private bool IsDisposedFast()
        {
            lock (_stateGate) return _disposed;
        }

        private void ApplyEventDeliveryLocked(QueuedEvent ev)
        {
            switch (ev.Kind)
            {
                case EventKind.Frame:
                    if (ev.Frame.SampleIndex > _lastDeliveredSampleIndex)
                    {
                        InvokeFrameSafe(ev.Frame);
                        _lastDeliveredSampleIndex = ev.Frame.SampleIndex;
                    }
                    break;
                case EventKind.PausedChanged:
                    InvokePausedSafe(ev.Paused);
                    break;
                case EventKind.SourceReset:
                    _lastDeliveredSampleIndex = -1;
                    InvokeResetSafe();
                    break;
            }
        }

        private void InvokeFrameSafe(RetainedFrame f)
        {
            try
            {
                Sink.OnSharedPcmFrame(f.SampleIndex, f.PcmBytes, f.IsSilence, f.CaptureMonotonicMicroseconds);
            }
            catch
            {
            }
        }

        private void InvokePausedSafe(bool paused)
        {
            try
            {
                Sink.OnSharedPlaybackPausedChanged(paused);
            }
            catch
            {
            }
        }

        private void InvokeResetSafe()
        {
            try
            {
                Sink.OnSharedSourceReset();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            bool shouldDetach;
            lock (_stateGate)
            {
                shouldDetach = !_disposed;
                _disposed = true;
                _pendingDuringReplay.Clear();
            }

            if (shouldDetach)
            {
                hub.Detach(this);
            }
        }
    }
}
