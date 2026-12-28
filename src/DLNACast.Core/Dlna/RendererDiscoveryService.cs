using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DLNACast.Core.Abstractions;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;

namespace DLNACast.Core.Dlna;

public sealed class RendererDiscoveryService : IRendererDiscovery
{
    private static readonly string[] SearchTargets =
    [
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:schemas-upnp-org:device:MediaRenderer:2",
        "urn:schemas-upnp-org:device:MediaRenderer:3",
    ];

    private static readonly string[] MiPlayMdnsServices =
    [
        MiPlayMdnsQuery.LyraServiceName,
        MiPlayMdnsQuery.ServiceName,
        "_miplay_audio._tcp.local",
    ];

    private readonly SsdpMulticastSearchClient _searchClient = new();
    private readonly UpnpSoapClient _soapClient = new();
    private readonly MiPlayMdnsDiscovery _miPlayMdns = new();
    private readonly RendererController _controller;
    private readonly Dictionary<IPAddress, RendererDevice> _miPlayMetadataCache = [];
    private Func<IPAddress, bool>? _isActiveMiPlayAddress;

    public RendererDiscoveryService() => _controller = new RendererController(_soapClient, ownsClient: false);

    public void SetActiveMiPlayAddressPredicate(Func<IPAddress, bool>? predicate) =>
        _isActiveMiPlayAddress = predicate;

    public async Task<IReadOnlyList<RendererDevice>> SearchAsync(CancellationToken cancellationToken)
    {
        var ssdpTask = SearchSsdpAsync(cancellationToken);
        var miPlayTask = SearchMiPlayAsync(cancellationToken);
        await Task.WhenAll(ssdpTask, miPlayTask).ConfigureAwait(false);

        var devices = new Dictionary<string, RendererDevice>(StringComparer.OrdinalIgnoreCase);
        var knownAddresses = new HashSet<IPAddress>();
        foreach (var renderer in await ssdpTask.ConfigureAwait(false))
        {
            devices[renderer.Udn] = renderer;
            knownAddresses.Add(renderer.Address);
        }

        foreach (var miPlay in await miPlayTask.ConfigureAwait(false))
        {
            if (knownAddresses.Contains(miPlay.Address)) continue;
            devices[miPlay.Udn] = miPlay;
            knownAddresses.Add(miPlay.Address);
        }

        return [.. devices.Values.OrderBy(device => device.FriendlyName, StringComparer.CurrentCultureIgnoreCase)];
    }

    private async Task<List<RendererDevice>> SearchSsdpAsync(CancellationToken cancellationToken)
    {
        var results = new List<RendererDevice>();
        IReadOnlyList<Uri> descriptionLocations;
        try
        {
            descriptionLocations = await _searchClient
                .SearchAsync(SearchTargets, TimeSpan.FromSeconds(2), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or TaskCanceledException)
        {
            return results;
        }

        foreach (var descriptionUrl in descriptionLocations)
        {
            try
            {
                var xml = await _soapClient.HttpClient.GetStringAsync(descriptionUrl, cancellationToken).ConfigureAwait(false);
                var renderer = RendererDescriptionParser.Parse(xml, descriptionUrl);
                var sink = await _controller.GetSinkProtocolInfoAsync(renderer, cancellationToken).ConfigureAwait(false);
                results.Add(renderer with { SinkProtocolInfo = sink });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException or UpnpException)
            {
                // A malformed or disappearing device must not prevent other renderers from appearing.
            }
        }

        return results;
    }

    private async Task<List<RendererDevice>> SearchMiPlayAsync(CancellationToken cancellationToken)
    {
        var localAddresses = GetLanIpv4Addresses();
        var candidates = new Dictionary<IPAddress, MiPlayMdnsDevice>();
        var mdnsTasks = new List<Task<IReadOnlyList<MiPlayMdnsDevice>>>();
        foreach (var localAddress in localAddresses)
        {
            foreach (var service in MiPlayMdnsServices)
            {
                mdnsTasks.Add(SearchMdnsSafeAsync(localAddress, service, cancellationToken));
            }
        }

        var mdnsBatches = await Task.WhenAll(mdnsTasks).ConfigureAwait(false);
        foreach (var batch in mdnsBatches)
        {
            foreach (var dev in batch)
            {
                if (dev.Address is null || IPAddress.IsLoopback(dev.Address)) continue;
                if (localAddresses.Contains(dev.Address)) continue;
                candidates.TryAdd(dev.Address, dev);
            }
        }

        var probeTasks = candidates.Select(kv => ResolveOrProbeMiPlaySpeakerAsync(kv.Key, kv.Value, cancellationToken));
        var probed = await Task.WhenAll(probeTasks).ConfigureAwait(false);
        return [.. probed.Where(item => item is not null).Cast<RendererDevice>()];
    }

    private async Task<RendererDevice?> ResolveOrProbeMiPlaySpeakerAsync(
        IPAddress address,
        MiPlayMdnsDevice mdnsDevice,
        CancellationToken cancellationToken)
    {
        // Acquire per-endpoint arbiter lease atomically so discovery probing never races
        // with an active or connecting MiPlay session on TCP 8899.
        if (_isActiveMiPlayAddress?.Invoke(address) == true)
        {
            lock (_miPlayMetadataCache)
            {
                if (_miPlayMetadataCache.TryGetValue(address, out var cached))
                {
                    return cached;
                }
            }
            return null;
        }

        await using var transientLease = await MiPlayControlEndpointArbiter
            .TryAcquireTransientAsync(address, cancellationToken)
            .ConfigureAwait(false);
        if (transientLease is null)
        {
            lock (_miPlayMetadataCache)
            {
                if (_miPlayMetadataCache.TryGetValue(address, out var cached))
                {
                    return cached;
                }
            }
            return null;
        }

        var device = await ProbeMiPlaySpeakerAsync(address, mdnsDevice, cancellationToken).ConfigureAwait(false);
        if (device is not null)
        {
            lock (_miPlayMetadataCache)
            {
                _miPlayMetadataCache[address] = device;
            }
        }
        return device;
    }

    private async Task<IReadOnlyList<MiPlayMdnsDevice>> SearchMdnsSafeAsync(
        IPAddress localAddress,
        string serviceName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _miPlayMdns
                .SearchAsync(localAddress, serviceName, TimeSpan.FromMilliseconds(1500), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return [];
        }
    }

    private static async Task<RendererDevice?> ProbeMiPlaySpeakerAsync(
        IPAddress address,
        MiPlayMdnsDevice mdnsDevice,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
        var ct = timeoutCts.Token;

        try
        {
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            tcp.NoDelay = true;
            await tcp.ConnectAsync(address, MiPlayProtocolConstants.DefaultControlPort, ct).ConfigureAwait(false);
            using var stream = tcp.GetStream();

            // Read initial 0x0028 legacy challenge (skipping any 0x0022 notify frames).
            (ushort Command, ushort Sequence, byte[] Payload) challenge = default;
            for (var i = 0; i < 4; i++)
            {
                var frame = await ReadCommandFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame.Command == MiPlayProtocolConstants.LegacySafetyChallengeCommand)
                {
                    challenge = frame;
                    break;
                }
            }

            if (challenge.Payload is null || challenge.Payload.Length == 0)
            {
                return null;
            }

            var versionBytes = Encoding.ASCII.GetBytes(MiPlayProtocolConstants.NativeSourceVersion12_4_8_13Payload);
            var ackBytes = ComputeLegacyChallengeResponse(challenge.Payload);
            var batch = Combine(
                EncodeCommandFrame(MiPlayProtocolConstants.NativeSourceVersionCommand, 0, versionBytes),
                EncodeCommandFrame(MiPlayProtocolConstants.LegacySafetyAcknowledgementCommand, challenge.Sequence, ackBytes),
                EncodeCommandFrame(MiPlayProtocolConstants.GetDeviceInfoCommand, 1, []));
            await stream.WriteAsync(batch, ct).ConfigureAwait(false);

            MiPlayLegacyDeviceInfoPayload? info = null;
            for (var i = 0; i < 8; i++)
            {
                var frame = await ReadCommandFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame.Command == MiPlayProtocolConstants.GetDeviceInfoAcknowledgementCommand)
                {
                    MiPlayLegacyDeviceInfoPayloadCodec.TryDecode(frame.Payload, out info, out _);
                    break;
                }
            }

            // Close TCP cleanly without sending CloseDevice (0x0002) so discovery probing
            // never tears down an active media session on the speaker.
            if (info is null)
            {
                return null;
            }

            var support = info.GetValue("support");
            if (!string.IsNullOrWhiteSpace(support) &&
                !support.Contains("audio", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var friendlyName = info.GetValue("miName");
            if (string.IsNullOrWhiteSpace(friendlyName))
            {
                friendlyName = mdnsDevice.FriendlyName;
            }

            var room = info.GetValue("roomName");
            var model = info.GetValue("model");
            var modelLabel = (string.IsNullOrWhiteSpace(room), string.IsNullOrWhiteSpace(model)) switch
            {
                (false, false) => $"{room} · {model}",
                (false, true) => room!,
                (true, false) => model!,
                _ => "MiPlay",
            };

            var deviceId = info.GetValue("deviceId");
            var udn = string.IsNullOrWhiteSpace(deviceId)
                ? $"miplay:{address}"
                : $"miplay:{deviceId}";
            var baseUri = new Uri($"http://{address}:{MiPlayProtocolConstants.DefaultControlPort}/");
            var endpoint = new UpnpServiceEndpoint("urn:xiaomi:miplay:1", baseUri, baseUri, baseUri);
            var volumeEndpoint = new UpnpServiceEndpoint("urn:xiaomi:miplay:volume:1", baseUri, baseUri, baseUri);
            return new RendererDevice(
                Udn: udn,
                FriendlyName: friendlyName,
                Manufacturer: "Xiaomi",
                ModelName: modelLabel,
                Address: address,
                DescriptionUrl: baseUri,
                AvTransport: endpoint,
                ConnectionManager: endpoint,
                RenderingControl: volumeEndpoint,
                SinkProtocolInfo: "miplay:audio/aac");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<IPAddress> GetLanIpv4Addresses()
    {
        var result = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var name = nic.Name;
            if (name.Contains("tun", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var bytes = unicast.Address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254) continue; // link-local APIPA
                result.Add(unicast.Address);
            }
        }
        return result;
    }

    private static byte[] EncodeCommandFrame(ushort command, ushort sequence, byte[] payload)
    {
        var buffer = new byte[MiPlayProtocolConstants.CommandHeaderLength + payload.Length];
        buffer[0] = MiPlayProtocolConstants.CommandFrameMagic;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(1, 2), command);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(3, 2), sequence);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(5, 4), payload.Length);
        payload.CopyTo(buffer.AsSpan(9));
        return buffer;
    }

    private static async Task<(ushort Command, ushort Sequence, byte[] Payload)> ReadCommandFrameAsync(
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

    private static byte[] Combine(params byte[][] parts)
    {
        var total = parts.Sum(part => part.Length);
        var buffer = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(buffer.AsSpan(offset));
            offset += part.Length;
        }
        return buffer;
    }

    public ValueTask DisposeAsync()
    {
        _controller.Dispose();
        _soapClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
