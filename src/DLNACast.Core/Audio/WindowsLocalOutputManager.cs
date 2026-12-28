using System.Diagnostics;
using System.Text.Json;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Localization;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;

namespace DLNACast.Core.Audio;

public sealed class WindowsLocalOutputManager : ILocalOutputManager, ILocalOutputCapabilities
{
    internal const string VirtualSpeakerName = "MiPlay Cast Virtual Speaker";
    internal const string LegacyVirtualSpeakerName = "DLNA Cast Virtual Speaker";

    private static readonly string[] KnownVirtualSpeakerPatterns =
    [
        VirtualSpeakerName,
        LegacyVirtualSpeakerName,
        "CABLE Input",
        "VB-Audio Virtual Cable",
        "Hi-Fi Cable Input",
        "VoiceMeeter Input",
        "Virtual Audio Cable",
        "Steam Streaming Speakers",
    ];

    private static readonly Role[] Roles = [Role.Console, Role.Multimedia, Role.Communications];
    private readonly IWindowsAudioOutputBackend _backend;
    private readonly string? _restoreStatePath;
    private string? _preferredSilentOutputEndpointId;

    public WindowsLocalOutputManager()
        : this(LiveWindowsAudioOutputBackend.Instance, GetDefaultRestoreStatePath())
    {
    }

    internal WindowsLocalOutputManager(IWindowsAudioOutputBackend backend, string? restoreStatePath = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _restoreStatePath = restoreStatePath;
    }

    private static string GetDefaultRestoreStatePath()
    {
        try
        {
            return Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "route-restore.json");
        }
        catch
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DLNACast",
                "route-restore.json");
        }
    }

    public static bool IsVirtualBusEndpoint(string? friendlyName) =>
        GetVirtualSpeakerPriority(friendlyName ?? string.Empty) >= 0;

    /// <summary>
    /// Restores the user's original Windows default audio endpoints if a previous MiPlay Cast
    /// process exited abnormally (crash / force-kill / power loss) while routed to a virtual speaker.
    /// Skips restoration if the recorded owner PID + start timestamp is still alive.
    /// </summary>
    public static void RestoreOrphanedSystemRouteIfNeeded() =>
        RestoreOrphanedSystemRouteIfNeeded(LiveWindowsAudioOutputBackend.Instance, GetDefaultRestoreStatePath());

    internal static bool RestoreOrphanedSystemRouteIfNeeded(
        IWindowsAudioOutputBackend backend,
        string restoreStatePath)
    {
        if (string.IsNullOrWhiteSpace(restoreStatePath) || !File.Exists(restoreStatePath))
        {
            return false;
        }

        RouteRestoreSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<RouteRestoreSnapshot>(File.ReadAllText(restoreStatePath));
        }
        catch
        {
            TryDeleteFile(restoreStatePath);
            return false;
        }

        if (snapshot is null || snapshot.Endpoints is null || snapshot.Endpoints.Count == 0)
        {
            TryDeleteFile(restoreStatePath);
            return false;
        }

        if (IsOwnerProcessStillAlive(snapshot.OwnerPid, snapshot.OwnerStartTimeUtcTicks))
        {
            return false;
        }

        var restoredAny = false;
        try
        {
            var currentDefaults = backend.GetDefaultSystemEndpoints(Roles);
            var matchesVirtual = currentDefaults.Values.Any(id =>
                string.Equals(id, snapshot.VirtualEndpointId, StringComparison.OrdinalIgnoreCase));
            if (matchesVirtual)
            {
                foreach (var (roleName, endpointId) in snapshot.Endpoints)
                {
                    if (Enum.TryParse<Role>(roleName, ignoreCase: true, out var role) &&
                        !string.IsNullOrWhiteSpace(endpointId))
                    {
                        try
                        {
                            backend.SetDefaultSystemEndpoint(endpointId, role);
                            restoredAny = true;
                        }
                        catch
                        {
                        }
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            TryDeleteFile(restoreStatePath);
        }

        return restoredAny;
    }

    private static bool IsOwnerProcessStillAlive(int pid, long startTimeUtcTicks)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            if (startTimeUtcTicks <= 0) return true;
            return Math.Abs(proc.StartTime.ToUniversalTime().Ticks - startTimeUtcTicks) < TimeSpan.TicksPerSecond * 2;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void SaveRestoreSnapshot(string virtualEndpointId, IReadOnlyDictionary<Role, string> previousEndpoints)
    {
        if (string.IsNullOrWhiteSpace(_restoreStatePath)) return;
        try
        {
            long startTicks = 0;
            try
            {
                using var self = Process.GetCurrentProcess();
                startTicks = self.StartTime.ToUniversalTime().Ticks;
            }
            catch
            {
            }

            var snapshot = new RouteRestoreSnapshot(
                OwnerPid: Environment.ProcessId,
                OwnerStartTimeUtcTicks: startTicks,
                VirtualEndpointId: virtualEndpointId,
                Endpoints: previousEndpoints.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value));
            var dir = Path.GetDirectoryName(_restoreStatePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _restoreStatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot));
            File.Move(tmp, _restoreStatePath, overwrite: true);
        }
        catch
        {
        }
    }

    private void ClearRestoreSnapshot()
    {
        if (!string.IsNullOrWhiteSpace(_restoreStatePath))
        {
            TryDeleteFile(_restoreStatePath);
        }
    }

    private sealed record RouteRestoreSnapshot(
        int OwnerPid,
        long OwnerStartTimeUtcTicks,
        string VirtualEndpointId,
        Dictionary<string, string> Endpoints);

    public string? PreferredSilentOutputEndpointId
    {
        get => Volatile.Read(ref _preferredSilentOutputEndpointId);
        set => Volatile.Write(
            ref _preferredSilentOutputEndpointId,
            string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    public bool IsVirtualSpeakerAvailable => TryResolveSilentEndpoint() is not null;

    public string? ResolvedVirtualSpeakerName => TryResolveSilentEndpoint()?.FriendlyName;

    public static int GetVirtualSpeakerPriority(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return -1;
        for (var i = 0; i < KnownVirtualSpeakerPatterns.Length; i++)
        {
            if (friendlyName.Contains(KnownVirtualSpeakerPatterns[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    public static string GetSingleAppDriverRequiredMessage() => SystemLanguage.Select(
        "单应用模式的“仅音箱播放”需要无声输出设备：建议安装微软签名的 VB-Cable（免关安全启动），或在下方选择电脑空闲输出口（如显示器音频）；也可关闭“仅音箱播放”。",
        "Single-app speaker-only playback needs a silent output endpoint: install Microsoft-signed VB-Cable (no Secure Boot changes), pick an unused PC audio output below (e.g. monitor HDMI), or turn off speaker-only playback.");

    private VirtualSpeakerEndpoint? TryResolveSilentEndpoint()
    {
        var preferredId = PreferredSilentOutputEndpointId;
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            var preferred = _backend.TryFindEndpointById(preferredId);
            if (preferred is not null) return preferred;
        }
        return _backend.TryFindVirtualSpeaker();
    }

    public ValueTask<ILocalOutputLease> RouteForCastAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        cancellationToken.ThrowIfCancellationRequested();
        var virtualSpeaker = TryResolveSilentEndpoint();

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
        SaveRestoreSnapshot(virtualSpeaker.Id, previousEndpoints);
        try
        {
            foreach (var role in Roles)
            {
                _backend.SetDefaultSystemEndpoint(virtualSpeaker.Id, role);
            }
            EnsureVirtualBusUnityGain(virtualSpeaker.Id);
        }
        catch
        {
            RestoreSystemDefaults(previousEndpoints);
            ClearRestoreSnapshot();
            throw;
        }

        return new SystemRouteLease(
            this,
            new CaptureSelection.SystemMix(virtualSpeaker.Id, virtualSpeaker.FriendlyName),
            previousEndpoints);
    }

    private void EnsureVirtualBusUnityGain(string virtualEndpointId)
    {
        if (!ReferenceEquals(_backend, LiveWindowsAudioOutputBackend.Instance)) return;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(virtualEndpointId);
            if (device.AudioEndpointVolume.Mute)
            {
                device.AudioEndpointVolume.Mute = false;
            }
            if (device.AudioEndpointVolume.MasterVolumeLevelScalar < 0.99f)
            {
                device.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
            }
        }
        catch
        {
        }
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
                owner.ClearRestoreSnapshot();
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
        VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId);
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
            VirtualSpeakerEndpoint? bestMatch = null;
            var bestPriority = int.MaxValue;
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var priority = GetVirtualSpeakerPriority(device.FriendlyName);
                    if (priority >= 0 && priority < bestPriority)
                    {
                        bestPriority = priority;
                        bestMatch = new VirtualSpeakerEndpoint(device.ID, device.FriendlyName);
                        if (bestPriority == 0) break;
                    }
                }
            }

            return bestMatch;
        }

        public VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId)
        {
            if (string.IsNullOrWhiteSpace(endpointId)) return null;
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (string.Equals(device.ID, endpointId, StringComparison.OrdinalIgnoreCase))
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
