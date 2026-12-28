using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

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
/// Standalone TCP 8899 volume client for idle MiPlay speakers (when no active
/// streaming control socket owns the speaker).
/// </summary>
public static class MiPlayVolumeClient
{
    public static async Task<int?> GetVolumeAsync(IPAddress address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
        var ct = timeoutCts.Token;

        await using var transientLease = await MiPlayControlEndpointArbiter
            .TryAcquireTransientAsync(address, ct)
            .ConfigureAwait(false);
        if (transientLease is null)
        {
            return null;
        }

        using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await tcp.ConnectAsync(address, MiPlayProtocolConstants.DefaultControlPort, ct).ConfigureAwait(false);
        await using var stream = tcp.GetStream();

        await CompleteChallengeAsync(stream, ct).ConfigureAwait(false);
        var getVol = MiPlayCommandFrameCodec.Encode(MiPlayProtocolConstants.GetVolumeCommand, 1, []);
        await stream.WriteAsync(getVol, ct).ConfigureAwait(false);

        int? result = null;
        for (var i = 0; i < 8; i++)
        {
            var frame = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (frame.Command == MiPlayProtocolConstants.GetVolumeAcknowledgementCommand &&
                frame.Sequence == 1 &&
                MiPlayLegacyStatusScalarCodec.TryDecode(frame.Payload, out var volume) &&
                volume <= 100)
            {
                result = (int)volume;
                break;
            }
        }

        return result;
    }

    public static async Task SetVolumeAsync(IPAddress address, int volume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        var clamped = Math.Clamp(volume, 0, 100);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
        var ct = timeoutCts.Token;

        await using var transientLease = await MiPlayControlEndpointArbiter
            .TryAcquireTransientAsync(address, ct)
            .ConfigureAwait(false);
        if (transientLease is null)
        {
            return;
        }

        using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await tcp.ConnectAsync(address, MiPlayProtocolConstants.DefaultControlPort, ct).ConfigureAwait(false);
        await using var stream = tcp.GetStream();

        await CompleteChallengeAsync(stream, ct).ConfigureAwait(false);
        var setVol = MiPlayCommandFrameCodec.Encode(
            MiPlayProtocolConstants.SetVolumeCommand,
            1,
            MiPlaySetVolumePayloadCodec.Encode((uint)clamped));
        await stream.WriteAsync(setVol, ct).ConfigureAwait(false);

        for (var i = 0; i < 8; i++)
        {
            var frame = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (frame.Command == MiPlayProtocolConstants.SetVolumeAcknowledgementCommand &&
                frame.Sequence == 1 &&
                MiPlayLegacyStatusScalarCodec.TryDecode(frame.Payload, out var ackVolume) &&
                ackVolume == (uint)clamped)
            {
                break;
            }
        }
    }

    private static async Task CompleteChallengeAsync(NetworkStream stream, CancellationToken ct)
    {
        (ushort Command, ushort Sequence, byte[] Payload) challenge = default;
        for (var i = 0; i < 4; i++)
        {
            var frame = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (frame.Command == MiPlayProtocolConstants.LegacySafetyChallengeCommand)
            {
                challenge = frame;
                break;
            }
        }

        if (challenge.Payload is null || challenge.Payload.Length == 0)
        {
            throw new InvalidOperationException("The MiPlay speaker did not send a legacy challenge.");
        }

        var versionBytes = Encoding.ASCII.GetBytes(MiPlayProtocolConstants.NativeSourceVersion12_4_8_13Payload);
        var ackBytes = ComputeLegacyChallengeResponse(challenge.Payload);
        var verFrame = MiPlayCommandFrameCodec.Encode(MiPlayProtocolConstants.NativeSourceVersionCommand, 0, versionBytes);
        var ackFrame = MiPlayCommandFrameCodec.Encode(MiPlayProtocolConstants.LegacySafetyAcknowledgementCommand, challenge.Sequence, ackBytes);
        var batch = new byte[verFrame.Length + ackFrame.Length];
        verFrame.CopyTo(batch, 0);
        ackFrame.CopyTo(batch, verFrame.Length);
        await stream.WriteAsync(batch, ct).ConfigureAwait(false);
    }

    private static async Task<(ushort Command, ushort Sequence, byte[] Payload)> ReadFrameAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var header = new byte[MiPlayProtocolConstants.CommandHeaderLength];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (header[0] != MiPlayProtocolConstants.CommandFrameMagic)
        {
            throw new InvalidDataException("Invalid MiPlay frame magic.");
        }

        var command = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1, 2));
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(3, 2));
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5, 4));
        if (length < 0 || length > 1024 * 1024)
        {
            throw new InvalidDataException("Invalid MiPlay payload length.");
        }

        var payload = length == 0 ? [] : new byte[length];
        if (length > 0)
        {
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        }

        return (command, sequence, payload);
    }

    private static byte[] ComputeLegacyChallengeResponse(byte[] challenge)
    {
        var keyHex = Convert.ToHexStringLower(MD5.HashData("0.0.0.0"u8));
        var keyBytes = Encoding.UTF8.GetBytes(keyHex);
        var macHex = Convert.ToHexStringLower(HMACSHA1.HashData(keyBytes, challenge));
        return Encoding.ASCII.GetBytes(macHex);
    }
}
