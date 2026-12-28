using System.Collections.Concurrent;
using System.Net;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Process-wide per-(IP, port) arbiter for MiPlay TCP control connections (default port 8899).
/// Guarantees strict mutual exclusion so at most one TCP 8899 connection (either an active
/// streaming session or a single serialized transient discovery/volume probe) can ever be
/// open to the same speaker at any instant.
/// </summary>
public static class MiPlayControlEndpointArbiter
{
    private static readonly ConcurrentDictionary<EndpointKey, EndpointSlot> Slots = new();

    /// <summary>
    /// Acquires exclusive session ownership for an endpoint. Rejects concurrent second
    /// sessions immediately so two transmitters can never open competing TCP 8899 sockets
    /// to the same speaker. If a brief transient probe/volume call is in flight, blocks new
    /// transients and waits for the in-flight transient to drain before returning.
    /// </summary>
    public static Task<IAsyncDisposable> AcquireSessionAsync(
        IPAddress address,
        CancellationToken cancellationToken) =>
        AcquireSessionAsync(address, MiPlayProtocolConstants.DefaultControlPort, cancellationToken);

    public static async Task<IAsyncDisposable> AcquireSessionAsync(
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        var key = new EndpointKey(address, port);
        var slot = Slots.GetOrAdd(key, static _ => new EndpointSlot());
        Task? waitForTransients = null;
        lock (slot.Gate)
        {
            if (slot.SessionOwned)
            {
                throw new InvalidOperationException(
                    $"Another active MiPlay session already owns {address}:{port}.");
            }
            slot.SessionOwned = true;
            if (slot.ActiveTransients > 0)
            {
                slot.TransientsDrained ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                waitForTransients = slot.TransientsDrained.Task;
            }
        }

        if (waitForTransients is not null)
        {
            try
            {
                await waitForTransients.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (slot.Gate)
                {
                    slot.SessionOwned = false;
                }
                throw;
            }
        }

        return new SessionLease(slot);
    }

    /// <summary>
    /// Attempts to acquire an exclusive short transient lease (for discovery probing or idle
    /// volume control). Returns null immediately if an active streaming/connecting session owns
    /// this endpoint. Serializes concurrent transient callers so two probes/volume clients can
    /// never open competing TCP 8899 sockets to the same speaker simultaneously.
    /// </summary>
    public static Task<IAsyncDisposable?> TryAcquireTransientAsync(
        IPAddress address,
        CancellationToken cancellationToken) =>
        TryAcquireTransientAsync(address, MiPlayProtocolConstants.DefaultControlPort, cancellationToken);

    public static async Task<IAsyncDisposable?> TryAcquireTransientAsync(
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        var key = new EndpointKey(address, port);
        var slot = Slots.GetOrAdd(key, static _ => new EndpointSlot());

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? waitForCurrentTransient = null;
            lock (slot.Gate)
            {
                if (slot.SessionOwned)
                {
                    return null;
                }
                if (slot.ActiveTransients == 0)
                {
                    slot.ActiveTransients = 1;
                    return new TransientLease(slot);
                }
                slot.TransientsDrained ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                waitForCurrentTransient = slot.TransientsDrained.Task;
            }

            await waitForCurrentTransient.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public static bool IsSessionOwned(IPAddress address, int port = MiPlayProtocolConstants.DefaultControlPort)
    {
        if (address is null) return false;
        if (!Slots.TryGetValue(new EndpointKey(address, port), out var slot)) return false;
        lock (slot.Gate)
        {
            return slot.SessionOwned;
        }
    }

    private readonly record struct EndpointKey(IPAddress Address, int Port);

    private sealed class EndpointSlot
    {
        public Lock Gate { get; } = new();
        public bool SessionOwned;
        public int ActiveTransients;
        public TaskCompletionSource? TransientsDrained;
    }

    private sealed class SessionLease(EndpointSlot slot) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            lock (slot.Gate)
            {
                slot.SessionOwned = false;
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TransientLease(EndpointSlot slot) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            TaskCompletionSource? toSignal = null;
            lock (slot.Gate)
            {
                if (slot.ActiveTransients > 0)
                {
                    slot.ActiveTransients--;
                }
                if (slot.ActiveTransients == 0 && slot.TransientsDrained is { } tcs)
                {
                    slot.TransientsDrained = null;
                    toSignal = tcs;
                }
            }
            toSignal?.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
