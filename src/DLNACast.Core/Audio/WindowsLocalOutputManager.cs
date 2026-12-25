using DLNACast.Core.Abstractions;
using DLNACast.Core.Localization;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;

namespace DLNACast.Core.Audio;

public sealed class WindowsLocalOutputManager : ILocalOutputManager, ILocalOutputCapabilities
{
    internal const string VirtualSpeakerName = "DLNA Cast Virtual Speaker";
    private static readonly Role[] Roles = [Role.Console, Role.Multimedia, Role.Communications];
    private readonly IWindowsAudioOutputBackend _backend;

    public WindowsLocalOutputManager()
        : this(LiveWindowsAudioOutputBackend.Instance)
    {
    }

    internal WindowsLocalOutputManager(IWindowsAudioOutputBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public bool IsVirtualSpeakerAvailable => _backend.TryFindVirtualSpeaker() is not null;

    public static string GetSingleAppDriverRequiredMessage() => SystemLanguage.Select(
        "单应用模式的“仅音箱播放”需要先安装虚拟音频驱动并重启 Windows；未安装驱动时仅全局模式支持，或关闭“仅音箱播放”。",
        "Speaker-only playback in single-app mode requires installing the bundled virtual audio driver and restarting Windows. Without it, use all-output mode or turn off speaker-only playback.");

    public ValueTask<ILocalOutputLease> RouteForCastAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        cancellationToken.ThrowIfCancellationRequested();
        var virtualSpeaker = _backend.TryFindVirtualSpeaker();

        return ValueTask.FromResult(selection switch
        {
            CaptureSelection.SystemMix systemMix when virtualSpeaker is not null =>
                RouteSystemAudio(virtualSpeaker),
            CaptureSelection.SystemMix systemMix =>
                MuteSystemAudio(systemMix),
            CaptureSelection.Process process when virtualSpeaker is not null =>
                RouteProcessAudio(process, virtualSpeaker),
            CaptureSelection.Process =>
                throw new InvalidOperationException(GetSingleAppDriverRequiredMessage()),
            _ => throw new ArgumentOutOfRangeException(nameof(selection))
        });
    }

    private ILocalOutputLease RouteSystemAudio(VirtualSpeakerEndpoint virtualSpeaker)
    {
        var previousEndpoints = _backend.GetDefaultSystemEndpoints(Roles);
        try
        {
            foreach (var role in Roles)
            {
                _backend.SetDefaultSystemEndpoint(virtualSpeaker.Id, role);
            }
        }
        catch
        {
            RestoreSystemDefaults(previousEndpoints);
            throw;
        }

        return new SystemRouteLease(
            this,
            new CaptureSelection.SystemMix(virtualSpeaker.Id, virtualSpeaker.FriendlyName),
            previousEndpoints);
    }

    private ILocalOutputLease MuteSystemAudio(CaptureSelection.SystemMix systemMix)
    {
        var wasMuted = _backend.GetEndpointMute(systemMix.EndpointId);
        if (!wasMuted)
        {
            _backend.SetEndpointMute(systemMix.EndpointId, true);
        }

        return new EndpointMuteLease(this, systemMix, wasMuted);
    }

    private ILocalOutputLease RouteProcessAudio(
        CaptureSelection.Process process,
        VirtualSpeakerEndpoint virtualSpeaker)
    {
        var previousEndpoints = Roles.ToDictionary(
            role => role,
            role => _backend.GetPersistedProcessEndpoint(process.ProcessId, role));

        try
        {
            foreach (var role in Roles)
            {
                _backend.SetPersistedProcessEndpoint(process.ProcessId, role, virtualSpeaker.Id);
            }
        }
        catch
        {
            RestoreProcessDefaults(process.ProcessId, previousEndpoints);
            throw;
        }

        // Process loopback is endpoint-independent and remains the most reliable
        // capture path. Routing the process to the silent virtual speaker removes
        // local playback without changing what the process capture receives.
        return new ProcessRouteLease(this, process, previousEndpoints);
    }

    private void RestoreSystemDefaults(IReadOnlyDictionary<Role, string> endpoints)
    {
        foreach (var (role, endpointId) in endpoints)
        {
            try { _backend.SetDefaultSystemEndpoint(endpointId, role); }
            catch { }
        }
    }

    private void RestoreProcessDefaults(
        int processId,
        IReadOnlyDictionary<Role, string?> endpoints)
    {
        foreach (var (role, endpointId) in endpoints)
        {
            try { _backend.SetPersistedProcessEndpoint(processId, role, endpointId); }
            catch { }
        }
    }

    private void RestoreEndpointMute(string endpointId, bool wasMuted)
    {
        try
        {
            _backend.SetEndpointMute(endpointId, wasMuted);
        }
        catch
        {
            // The endpoint may have been unplugged or removed while casting.
            // Cleanup must remain safe during app shutdown and device changes.
        }
    }

    private sealed class SystemRouteLease(
        WindowsLocalOutputManager owner,
        CaptureSelection captureSelection,
        IReadOnlyDictionary<Role, string> previousEndpoints) : ILocalOutputLease
    {
        private int _restored;
        public CaptureSelection CaptureSelection { get; } = captureSelection;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _restored, 1) == 0)
            {
                owner.RestoreSystemDefaults(previousEndpoints);
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class EndpointMuteLease(
        WindowsLocalOutputManager owner,
        CaptureSelection.SystemMix captureSelection,
        bool wasMuted) : ILocalOutputLease
    {
        private int _restored;
        public CaptureSelection CaptureSelection { get; } = captureSelection;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _restored, 1) == 0)
            {
                owner.RestoreEndpointMute(captureSelection.EndpointId, wasMuted);
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ProcessRouteLease(
        WindowsLocalOutputManager owner,
        CaptureSelection captureSelection,
        IReadOnlyDictionary<Role, string?> previousEndpoints) : ILocalOutputLease
    {
        private int _restored;
        public CaptureSelection CaptureSelection { get; } = captureSelection;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _restored, 1) == 0 &&
                CaptureSelection is CaptureSelection.Process process)
            {
                owner.RestoreProcessDefaults(process.ProcessId, previousEndpoints);
            }
            return ValueTask.CompletedTask;
        }
    }

    internal sealed record VirtualSpeakerEndpoint(string Id, string FriendlyName);

    internal interface IWindowsAudioOutputBackend
    {
        VirtualSpeakerEndpoint? TryFindVirtualSpeaker();
        IReadOnlyDictionary<Role, string> GetDefaultSystemEndpoints(IReadOnlyList<Role> roles);
        void SetDefaultSystemEndpoint(string endpointId, Role role);
        string? GetPersistedProcessEndpoint(int processId, Role role);
        void SetPersistedProcessEndpoint(int processId, Role role, string? endpointId);
        bool GetEndpointMute(string endpointId);
        void SetEndpointMute(string endpointId, bool muted);
    }

    private sealed class LiveWindowsAudioOutputBackend : IWindowsAudioOutputBackend
    {
        public static LiveWindowsAudioOutputBackend Instance { get; } = new();

        public VirtualSpeakerEndpoint? TryFindVirtualSpeaker()
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (device.FriendlyName.Contains(VirtualSpeakerName, StringComparison.OrdinalIgnoreCase))
                    {
                        return new VirtualSpeakerEndpoint(device.ID, device.FriendlyName);
                    }
                }
            }

            return null;
        }

        public IReadOnlyDictionary<Role, string> GetDefaultSystemEndpoints(IReadOnlyList<Role> roles)
        {
            var previousEndpoints = new Dictionary<Role, string>(roles.Count);
            using var enumerator = new MMDeviceEnumerator();
            foreach (var role in roles)
            {
                using var previous = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                previousEndpoints[role] = previous.ID;
            }
            return previousEndpoints;
        }

        public void SetDefaultSystemEndpoint(string endpointId, Role role) =>
            WindowsAudioPolicy.SetDefaultEndpoint(endpointId, role);

        public string? GetPersistedProcessEndpoint(int processId, Role role) =>
            WindowsAudioPolicy.GetPersistedDefaultEndpoint(processId, role);

        public void SetPersistedProcessEndpoint(int processId, Role role, string? endpointId) =>
            WindowsAudioPolicy.SetPersistedDefaultEndpoint(processId, role, endpointId);

        public bool GetEndpointMute(string endpointId)
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            return device.AudioEndpointVolume.Mute;
        }

        public void SetEndpointMute(string endpointId, bool muted)
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            device.AudioEndpointVolume.Mute = muted;
        }
    }
}
