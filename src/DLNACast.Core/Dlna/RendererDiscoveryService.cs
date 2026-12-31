using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Localization;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;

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
    private Func<string?>? _savedPhysicalDefaultEndpointIdProvider;

    public RendererDiscoveryService() => _controller = new RendererController(_soapClient, ownsClient: false);

    public void SetActiveMiPlayAddressPredicate(Func<IPAddress, bool>? predicate) =>
        _isActiveMiPlayAddress = predicate;

    public void SetSavedPhysicalDefaultEndpointIdProvider(Func<string?>? provider) =>
        _savedPhysicalDefaultEndpointIdProvider = provider;

    public async Task<IReadOnlyList<RendererDevice>> SearchAsync(CancellationToken cancellationToken)
    {
        var ssdpTask = SearchSsdpSafeAsync(cancellationToken);
        var miPlayTask = SearchMiPlaySafeAsync(cancellationToken);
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

        var orderedNetwork = devices.Values
            .OrderBy(device => device.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        orderedNetwork.AddRange(SearchLocalSpeakers());
        return orderedNetwork;
    }

    private async Task<List<RendererDevice>> SearchSsdpSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await SearchSsdpAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private async Task<List<RendererDevice>> SearchMiPlaySafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await SearchMiPlayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private List<RendererDevice> SearchLocalSpeakers()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? targetId = null;
            string? targetFriendlyName = null;
            var isLivePhysicalDefault = false;

            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (!WindowsLocalOutputManager.IsVirtualBusEndpoint(defaultDevice.FriendlyName))
                {
                    targetId = defaultDevice.ID;
                    targetFriendlyName = defaultDevice.FriendlyName;
                    isLivePhysicalDefault = true;
                }
            }
            catch
            {
            }

            // While wireless speaker-only casting temporarily routes Windows' default audio
            // to a virtual bus (e.g. VB-Cable), prefer the exact pre-cast physical default
            // saved by WindowsLocalOutputManager, falling back to the primary physical speaker.
            if (targetId is null)
            {
                var savedId = _savedPhysicalDefaultEndpointIdProvider?.Invoke();
                if (!string.IsNullOrWhiteSpace(savedId))
                {
                    try
                    {
                        using var savedDevice = enumerator.GetDevice(savedId);
                        if (savedDevice.State == DeviceState.Active &&
                            !WindowsLocalOutputManager.IsVirtualBusEndpoint(savedDevice.FriendlyName))
                        {
                            targetId = savedDevice.ID;
                            targetFriendlyName = savedDevice.FriendlyName;
                            isLivePhysicalDefault = true;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (targetId is null)
            {
                string? fallbackSpdifId = null;
                string? fallbackSpdifName = null;
                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    using (device)
                    {
                        if (WindowsLocalOutputManager.IsVirtualBusEndpoint(device.FriendlyName))
                        {
                            continue;
                        }
                        if (WindowsLocalOutputManager.IsDigitalSpdifEndpoint(device.FriendlyName))
                        {
                            fallbackSpdifId ??= device.ID;
                            fallbackSpdifName ??= device.FriendlyName;
                            continue;
                        }
                        targetId = device.ID;
                        targetFriendlyName = device.FriendlyName;
                        break;
                    }
                }
                if (targetId is null && fallbackSpdifId is not null)
                {
                    targetId = fallbackSpdifId;
                    targetFriendlyName = fallbackSpdifName;
                }
            }

            if (targetId is null || string.IsNullOrWhiteSpace(targetFriendlyName))
            {
                return [];
            }

            var localUri = new Uri("http://127.0.0.1/local-speaker");
            var audioEndpoint = new UpnpServiceEndpoint("urn:windows:local:audio:1", localUri, localUri, localUri);
            var volumeEndpoint = new UpnpServiceEndpoint("urn:windows:local:volume:1", localUri, localUri, localUri);
            var friendly = SystemLanguage.Select(
                $"本机 · {targetFriendlyName}",
                $"PC · {targetFriendlyName}");
            var model = isLivePhysicalDefault
                ? SystemLanguage.Select("本机默认音箱 · 零延迟直出", "Default PC speaker · 0 ms direct")
                : SystemLanguage.Select("本机音频输出", "PC audio output");
            var renderer = new RendererDevice(
                Udn: $"local:{targetId}",
                FriendlyName: friendly,
                Manufacturer: SystemLanguage.Select("本机音箱", "PC Speaker"),
                ModelName: model,
                Address: IPAddress.Loopback,
                DescriptionUrl: localUri,
                AvTransport: audioEndpoint,
                ConnectionManager: audioEndpoint,
                RenderingControl: volumeEndpoint,
                SinkProtocolInfo: "local-pcm");
            return [renderer];
        }
        catch
        {
            return [];
        }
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
        // Avoid opening extra TCP 8899 connections when an active MiPlay session already owns the speaker.
        if (_isActiveMiPlayAddress?.Invoke(address) == true ||
            MiPlayRustCore.IsControlEndpointSessionOwned(address))
        {
            lock (_miPlayMetadataCache)
            {
                return _miPlayMetadataCache.TryGetValue(address, out var cached) ? cached : null;
            }
        }

        var json = await Task.Run(
                () => MiPlayRustCore.TryProbeDeviceInfoJson(
                    address,
                    MiPlayProtocolConstants.DefaultControlPort,
                    timeoutMs: 1200),
                cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            lock (_miPlayMetadataCache)
            {
                return _miPlayMetadataCache.TryGetValue(address, out var cached) ? cached : null;
            }
        }

        var device = ParseMiPlayDeviceInfo(address, mdnsDevice, json);
        if (device is not null)
        {
            lock (_miPlayMetadataCache)
            {
                _miPlayMetadataCache[address] = device;
            }
        }
        return device;
    }

    private static RendererDevice? ParseMiPlayDeviceInfo(
        IPAddress address,
        MiPlayMdnsDevice mdnsDevice,
        string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? GetField(string key) =>
                root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
                    ? prop.GetString()
                    : null;

            var support = GetField("support");
            if (!string.IsNullOrWhiteSpace(support) &&
                !support.Contains("audio", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var friendlyName = GetField("miName");
            if (string.IsNullOrWhiteSpace(friendlyName))
            {
                friendlyName = mdnsDevice.FriendlyName;
            }

            var room = GetField("roomName");
            var model = GetField("model");
            var modelLabel = (string.IsNullOrWhiteSpace(room), string.IsNullOrWhiteSpace(model)) switch
            {
                (false, false) => $"{room} · {model}",
                (false, true) => room!,
                (true, false) => model!,
                _ => "MiPlay",
            };

            var deviceId = GetField("deviceId");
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
        catch (JsonException)
        {
            return null;
        }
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
                if (bytes[0] == 169 && bytes[1] == 254) continue;
                result.Add(unicast.Address);
            }
        }
        return result;
    }

    public ValueTask DisposeAsync()
    {
        _controller.Dispose();
        _soapClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
