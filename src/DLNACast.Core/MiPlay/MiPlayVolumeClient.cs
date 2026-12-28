using System.Net;

namespace DLNACast.Core.MiPlay;

public enum MiPlayVolumeBridgeState
{
    Idle,
    Connecting,
    Streaming,
}

public sealed record MiPlayActiveVolumeBridge(
    MiPlayVolumeBridgeState State,
    Func<int?> GetCurrentVolume,
    Func<int, CancellationToken, Task> SetVolumeAsync,
    Func<int, CancellationToken, Task>? QueuePendingVolumeAsync = null);

/// <summary>
/// Idle-speaker volume client backed by the Rust core (`miplay_core.dll`) so
/// endpoint arbitration, legacy challenge crypto, and TCP 8899 framing stay shared.
/// </summary>
public static class MiPlayVolumeClient
{
    public static Task<int?> GetVolumeAsync(IPAddress address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(
            () => MiPlayRustCore.TryGetIdleVolume(address, MiPlayProtocolConstants.DefaultControlPort, timeoutMs: 2000),
            cancellationToken);
    }

    public static Task SetVolumeAsync(IPAddress address, int volume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        cancellationToken.ThrowIfCancellationRequested();
        var clamped = Math.Clamp(volume, 0, 100);
        return Task.Run(
            () => MiPlayRustCore.TrySetIdleVolume(address, clamped, MiPlayProtocolConstants.DefaultControlPort, timeoutMs: 2000),
            cancellationToken);
    }
}
