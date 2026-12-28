using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;

namespace DLNACast.Core.MiPlay;

public interface IMiPlayPcmCaptureLease : IAsyncDisposable
{
    Task SwitchAsync(CaptureSelection selection, CancellationToken cancellationToken = default);
}

/// <summary>
/// Owns at most one Windows loopback capture source shared across all active
/// <see cref="MiPlayRustSessionRunner"/> instances (single, multi-speaker, and
/// stereo split). Fans out 512-sample (10.67 ms) stereo frames directly to each
/// speaker's <see cref="PcmFrameBuffer"/> (which applies channel routing).
/// </summary>
public sealed class MiPlaySharedPcmCaptureHub(IAudioSourceCatalog audioSources)
{
    private readonly IAudioSourceCatalog _audioSources =
        audioSources ?? throw new ArgumentNullException(nameof(audioSources));
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Lock _subscribersGate = new();
    private readonly List<Subscriber> _subscribers = [];

    private SwitchableAudioCaptureSource? _capture;
    private PcmFrameBuffer? _ingestBuffer;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private CaptureSelection? _activeSelection;

    public async Task<IMiPlayPcmCaptureLease> AcquireLeaseAsync(
        CaptureSelection selection,
        PcmFrameBuffer destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(destination);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_capture is null || _ingestBuffer is null)
            {
                var ingest = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAacEld);
                var capture = new SwitchableAudioCaptureSource(_audioSources, selection);
                var pumpCts = new CancellationTokenSource();
                try
                {
                    await capture.StartAsync(ingest, pumpCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    pumpCts.Dispose();
                    await capture.DisposeAsync().ConfigureAwait(false);
                    await ingest.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                _ingestBuffer = ingest;
                _capture = capture;
                _pumpCts = pumpCts;
                _activeSelection = selection;
                _pumpTask = Task.Run(() => RunPumpAsync(ingest, pumpCts.Token));
            }
            else if (!Equals(_activeSelection, selection))
            {
                await _capture.SwitchAsync(selection, cancellationToken).ConfigureAwait(false);
                _activeSelection = selection;
            }

            var subscriber = new Subscriber(destination);
            lock (_subscribersGate)
            {
                // Align existing and newly joined speakers to the exact next captured frame.
                foreach (var existing in _subscribers)
                {
                    existing.Destination.TrimToLatest(0);
                }
                destination.TrimToLatest(0);
                _subscribers.Add(subscriber);
            }

            return new Lease(this, subscriber);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task SwitchCaptureAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_capture is null || Equals(_activeSelection, selection))
            {
                return;
            }

            await _capture.SwitchAsync(selection, cancellationToken).ConfigureAwait(false);
            _activeSelection = selection;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async ValueTask ReleaseLeaseAsync(Subscriber subscriber)
    {
        SwitchableAudioCaptureSource? captureToStop = null;
        PcmFrameBuffer? ingestToDispose = null;
        CancellationTokenSource? ctsToCancel = null;
        Task? pumpToAwait = null;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool shouldStop;
            lock (_subscribersGate)
            {
                _subscribers.Remove(subscriber);
                shouldStop = _subscribers.Count == 0;
            }

            if (shouldStop)
            {
                captureToStop = _capture;
                ingestToDispose = _ingestBuffer;
                ctsToCancel = _pumpCts;
                pumpToAwait = _pumpTask;
                _capture = null;
                _ingestBuffer = null;
                _pumpCts = null;
                _pumpTask = null;
                _activeSelection = null;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }
        if (ingestToDispose is not null)
        {
            ingestToDispose.Complete();
        }
        if (captureToStop is not null)
        {
            try { await captureToStop.StopAsync().ConfigureAwait(false); } catch { }
            try { await captureToStop.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (pumpToAwait is not null)
        {
            try { await pumpToAwait.ConfigureAwait(false); } catch { }
        }
        if (ingestToDispose is not null)
        {
            await ingestToDispose.DisposeAsync().ConfigureAwait(false);
        }
        ctsToCancel?.Dispose();
    }

    private async Task RunPumpAsync(PcmFrameBuffer ingest, CancellationToken cancellationToken)
    {
        Subscriber[] snapshot = [];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (ingest.BufferedFrames > 2)
                {
                    ingest.TrimToLatest(1);
                }

                var next = await ingest.ReadNextCapturedFrameAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (next is not PcmFrameRead frame)
                {
                    return;
                }

                lock (_subscribersGate)
                {
                    if (_subscribers.Count == 0) continue;
                    snapshot = _subscribers.ToArray();
                }

                foreach (var subscriber in snapshot)
                {
                    subscriber.Write(frame);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            // Individual subscriber sessions time out or stop cleanly via their own tokens.
        }
    }

    private sealed class Subscriber(PcmFrameBuffer destination)
    {
        private readonly byte[]? _accumulator =
            destination.FrameByteCount > PcmFrameFormat.MiPlayAacEld.BytesPerFrame
                ? new byte[destination.FrameByteCount]
                : null;
        private int _accumulated;
        private ulong _accumulatedPtsUs;

        public PcmFrameBuffer Destination { get; } = destination;

        public void Write(PcmFrameRead frame)
        {
            if (_accumulator is null || Destination.FrameByteCount == frame.Bytes.Length)
            {
                Destination.Write(frame.Bytes, frame.PresentationTimeMicroseconds);
                return;
            }

            var src = frame.Bytes.AsSpan();
            var offset = 0;
            while (offset < src.Length)
            {
                if (_accumulated == 0)
                {
                    _accumulatedPtsUs = frame.PresentationTimeMicroseconds;
                }

                var copy = Math.Min(_accumulator.Length - _accumulated, src.Length - offset);
                src.Slice(offset, copy).CopyTo(_accumulator.AsSpan(_accumulated));
                _accumulated += copy;
                offset += copy;

                if (_accumulated == _accumulator.Length)
                {
                    Destination.Write(_accumulator, _accumulatedPtsUs);
                    _accumulated = 0;
                }
            }
        }
    }

    private sealed class Lease(MiPlaySharedPcmCaptureHub hub, Subscriber subscriber)
        : IMiPlayPcmCaptureLease
    {
        private int _disposed;

        public Task SwitchAsync(CaptureSelection selection, CancellationToken cancellationToken = default) =>
            hub.SwitchCaptureAsync(selection, cancellationToken);

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0
                ? hub.ReleaseLeaseAsync(subscriber)
                : ValueTask.CompletedTask;
    }
}
