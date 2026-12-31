using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Localization;
using DLNACast.Core.Models;
using Microsoft.Win32;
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
    internal static readonly Lock EndpointVolumeSyncGate = new();

    private readonly IWindowsAudioOutputBackend _backend;
    private readonly string? _recoveryFilePath;
    private readonly Dictionary<string, int> _mutedEndpointLeaseCounts = new(StringComparer.OrdinalIgnoreCase);
    private string? _savedPhysicalDefaultEndpointId;
    private readonly Action<string>? _log;
    private string? _preferredSilentOutputEndpointId;

    public WindowsLocalOutputManager(string? recoveryFilePath = null, Action<string>? log = null)
        : this(LiveWindowsAudioOutputBackend.Instance, recoveryFilePath, log)
    {
    }

    internal WindowsLocalOutputManager(
        IWindowsAudioOutputBackend backend,
        string? recoveryFilePath = null,
        Action<string>? log = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _recoveryFilePath = recoveryFilePath;
        _log = log;
    }

    public string? PreferredSilentOutputEndpointId
    {
        get => Volatile.Read(ref _preferredSilentOutputEndpointId);
        set => Volatile.Write(
            ref _preferredSilentOutputEndpointId,
            string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    public bool IsVirtualSpeakerAvailable => TryResolveSilentEndpoint() is not null;

    public string? ResolvedVirtualSpeakerName => TryResolveSilentEndpoint()?.FriendlyName;

    public bool IsEndpointMutedByLease(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return false;
        lock (EndpointVolumeSyncGate)
        {
            return _mutedEndpointLeaseCounts.TryGetValue(endpointId, out var count) && count > 0;
        }
    }

    public string? SavedPhysicalDefaultEndpointId
    {
        get
        {
            lock (EndpointVolumeSyncGate) return _savedPhysicalDefaultEndpointId;
        }
    }

    public static bool IsVirtualBusEndpoint(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName) && GetVirtualSpeakerPriority(friendlyName) >= 0;

    public static bool IsDigitalSpdifEndpoint(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;
        return friendlyName.Contains("Digital Output", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("Digital Audio", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("S/PDIF", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("SPDIF", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("光纤", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryGetDefaultPhysicalOutputEndpointId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return IsVirtualBusEndpoint(defaultDevice.FriendlyName) ? null : defaultDevice.ID;
        }
        catch
        {
            return null;
        }
    }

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

    internal static string NormalizeEndpointId(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return string.Empty;
        const string prefix = @"\\?\SWD#MMDEVAPI#";
        var normalized = endpointId.Trim();
        if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[prefix.Length..];
        }
        var suffixIndex = normalized.IndexOf("#{", StringComparison.Ordinal);
        if (suffixIndex > 0)
        {
            normalized = normalized[..suffixIndex];
        }
        return normalized;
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
                RouteSystemAudio(systemMix, virtualSpeaker),
            CaptureSelection.SystemMix systemMix =>
                MuteSystemAudio(systemMix),
            CaptureSelection.Process process when virtualSpeaker is not null =>
                RouteProcessAudio(process, virtualSpeaker),
            CaptureSelection.Process =>
                throw new InvalidOperationException(GetSingleAppDriverRequiredMessage()),
            _ => throw new ArgumentOutOfRangeException(nameof(selection))
        });
    }

    public static string DescribeAudioEnvironmentSnapshot(string? preferredSilentOutputEndpointId)
    {
        var sb = new StringBuilder();
        if (!OperatingSystem.IsWindows())
        {
            sb.AppendLine("Audio environment snapshot is only available on Windows.");
            return sb.ToString();
        }

        sb.AppendLine($"PreferredSilentOutputEndpointId: {preferredSilentOutputEndpointId ?? "(auto)"}");
        var endpointNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            sb.AppendLine("Default Render Endpoints:");
            foreach (var role in Roles)
            {
                try
                {
                    using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                    var mute = def.AudioEndpointVolume.Mute;
                    var tag = GetVirtualSpeakerPriority(def.FriendlyName) >= 0 ? " [Virtual]" : string.Empty;
                    sb.AppendLine($"  {role}: {def.FriendlyName}{tag} (Mute={mute})");
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"  {role}: <error: {ex.Message}>");
                }
            }

            sb.AppendLine("Active Render Endpoints:");
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var normalizedId = NormalizeEndpointId(device.ID);
                    endpointNames[normalizedId] = device.FriendlyName;
                    var mute = false;
                    var sessionCount = -1;
                    try { mute = device.AudioEndpointVolume.Mute; } catch { }
                    try { sessionCount = device.AudioSessionManager.Sessions.Count; } catch { }
                    var tag = GetVirtualSpeakerPriority(device.FriendlyName) >= 0 ? " [Virtual]" : string.Empty;
                    sb.AppendLine($"  - {device.FriendlyName}{tag} (Mute={mute}, Sessions={sessionCount})");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"Render endpoint enumeration failed: {ex.Message}");
        }

        try
        {
            const string defaultEndpointKeyPath = @"Software\Microsoft\Multimedia\Audio\DefaultEndpoint";
            using var rootKey = Registry.CurrentUser.OpenSubKey(defaultEndpointKeyPath, writable: false);
            var roleValueNames = new[] { ("Console", "000_000"), ("Multimedia", "001_000"), ("Communications", "002_000") };
            var pinnedLines = new List<string>();
            if (rootKey is not null)
            {
                foreach (var subKeyName in rootKey.GetSubKeyNames())
                {
                    try
                    {
                        using var subKey = rootKey.OpenSubKey(subKeyName, writable: false);
                        if (subKey is null) continue;
                        var imagePath = subKey.GetValue(null) as string;
                        var exeName = string.IsNullOrWhiteSpace(imagePath)
                            ? subKeyName
                            : Path.GetFileName(imagePath);
                        var parts = new List<string>();
                        foreach (var (roleName, valueName) in roleValueNames)
                        {
                            if (subKey.GetValue(valueName) is string rawEndpoint && !string.IsNullOrWhiteSpace(rawEndpoint))
                            {
                                var norm = NormalizeEndpointId(rawEndpoint);
                                var friendly = endpointNames.TryGetValue(norm, out var name) ? name : "(disconnected)";
                                parts.Add($"{roleName}={friendly}");
                            }
                        }
                        if (parts.Count > 0)
                        {
                            pinnedLines.Add($"  - {exeName}: {string.Join(", ", parts)}");
                        }
                    }
                    catch
                    {
                    }
                }
            }

            sb.AppendLine("Pinned Per-App Render Endpoints:");
            if (pinnedLines.Count == 0)
            {
                sb.AppendLine("  (none)");
            }
            else
            {
                foreach (var line in pinnedLines) sb.AppendLine(line);
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"Per-app binding inspection failed: {ex.Message}");
        }

        return sb.ToString();
    }

    public void RecoverStuckSystemDefaultIfNeeded()
    {
        try
        {
            _backend.ClearStuckPerAppVirtualSpeakerBindings(_log);
        }
        catch
        {
            // Recovery is best-effort and must never block startup.
        }

        if (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_recoveryFilePath);
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (saved is { Count: > 0 })
            {
                var current = _backend.GetDefaultSystemEndpoints(Roles);
                var stuckOnVirtual = current.Values.Any(id => _backend.IsVirtualSpeakerEndpoint(id));
                if (stuckOnVirtual)
                {
                    var fallback = _backend.TryFindFallbackPhysicalSpeaker()?.Id;
                    var restored = new Dictionary<Role, string>();
                    foreach (var role in Roles)
                    {
                        if (saved.TryGetValue(role.ToString(), out var savedId) &&
                            !string.IsNullOrWhiteSpace(savedId) &&
                            !_backend.IsVirtualSpeakerEndpoint(savedId))
                        {
                            restored[role] = savedId;
                        }
                        else if (fallback is not null)
                        {
                            restored[role] = fallback;
                        }
                    }

                    if (restored.Count > 0)
                    {
                        RestoreSystemDefaults(restored);
                        _log?.Invoke($"Startup recovery restored stuck system default endpoints ({string.Join(", ", restored.Keys)}).");
                    }
                }
            }
        }
        catch
        {
            // Recovery is best-effort and must never block startup.
        }
        finally
        {
            DeleteRecoveryFile();
        }
    }

    private ILocalOutputLease RouteSystemAudio(
        CaptureSelection.SystemMix systemMix,
        VirtualSpeakerEndpoint virtualSpeaker)
    {
        var rawPrevious = _backend.GetDefaultSystemEndpoints(Roles);
        var preferredPhysicalId =
            !string.IsNullOrWhiteSpace(systemMix.EndpointId) &&
            !string.Equals(systemMix.EndpointId, virtualSpeaker.Id, StringComparison.OrdinalIgnoreCase) &&
            !_backend.IsVirtualSpeakerEndpoint(systemMix.EndpointId)
                ? systemMix.EndpointId
                : null;
        var fallbackId = preferredPhysicalId ?? _backend.TryFindFallbackPhysicalSpeaker()?.Id;
        var previousEndpoints = new Dictionary<Role, string>(rawPrevious.Count);
        foreach (var (role, endpointId) in rawPrevious)
        {
            var isVirtual = string.Equals(endpointId, virtualSpeaker.Id, StringComparison.OrdinalIgnoreCase) ||
                            _backend.IsVirtualSpeakerEndpoint(endpointId);
            if (isVirtual && fallbackId is not null)
            {
                previousEndpoints[role] = fallbackId;
            }
            else
            {
                previousEndpoints[role] = endpointId;
            }
        }

        var savedPhysicalId = previousEndpoints.TryGetValue(Role.Multimedia, out var mmPrev) &&
                              !string.IsNullOrWhiteSpace(mmPrev) &&
                              !string.Equals(mmPrev, virtualSpeaker.Id, StringComparison.OrdinalIgnoreCase) &&
                              !_backend.IsVirtualSpeakerEndpoint(mmPrev)
            ? mmPrev
            : fallbackId;

        SaveRecoveryFile(previousEndpoints);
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
            DeleteRecoveryFile();
            throw;
        }

        if (!string.IsNullOrWhiteSpace(savedPhysicalId))
        {
            lock (EndpointVolumeSyncGate) _savedPhysicalDefaultEndpointId = savedPhysicalId;
        }

        return new SystemRouteLease(
            this,
            new CaptureSelection.SystemMix(virtualSpeaker.Id, virtualSpeaker.FriendlyName),
            previousEndpoints);
    }

    private void SaveRecoveryFile(IReadOnlyDictionary<Role, string> endpoints)
    {
        if (string.IsNullOrWhiteSpace(_recoveryFilePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_recoveryFilePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var payload = endpoints.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value);
            var tmp = _recoveryFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
            File.Move(tmp, _recoveryFilePath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence only.
        }
    }

    private void DeleteRecoveryFile()
    {
        if (string.IsNullOrWhiteSpace(_recoveryFilePath)) return;
        try
        {
            if (File.Exists(_recoveryFilePath)) File.Delete(_recoveryFilePath);
        }
        catch
        {
        }
    }

    private ILocalOutputLease MuteSystemAudio(CaptureSelection.SystemMix systemMix)
    {
        bool wasMuted;
        lock (EndpointVolumeSyncGate)
        {
            wasMuted = _backend.GetEndpointMute(systemMix.EndpointId);
            if (!wasMuted)
            {
                _backend.SetEndpointMute(systemMix.EndpointId, true);
            }
            _mutedEndpointLeaseCounts[systemMix.EndpointId] =
                _mutedEndpointLeaseCounts.TryGetValue(systemMix.EndpointId, out var current)
                    ? current + 1
                    : 1;
        }

        return new EndpointMuteLease(this, systemMix, wasMuted);
    }

    private ILocalOutputLease RouteProcessAudio(
        CaptureSelection.Process process,
        VirtualSpeakerEndpoint virtualSpeaker)
    {
        var targetPids = process.IncludeChildren
            ? _backend.GetProcessTreeIds(process.ProcessId)
            : [process.ProcessId];
        if (targetPids.Count == 0)
        {
            targetPids = [process.ProcessId];
        }

        var routed = new List<(int ProcessId, IReadOnlyDictionary<Role, string?> PreviousEndpoints)>(targetPids.Count);
        foreach (var pid in targetPids)
        {
            var isPrimary = pid == process.ProcessId;
            var previousEndpoints = new Dictionary<Role, string?>(Roles.Length);
            try
            {
                foreach (var role in Roles)
                {
                    var prev = _backend.GetPersistedProcessEndpoint(pid, role);
                    if (!string.IsNullOrWhiteSpace(prev))
                    {
                        var normalizedPrev = NormalizeEndpointId(prev);
                        if (string.Equals(normalizedPrev, NormalizeEndpointId(virtualSpeaker.Id), StringComparison.OrdinalIgnoreCase) ||
                            _backend.IsVirtualSpeakerEndpoint(normalizedPrev))
                        {
                            prev = null;
                        }
                    }
                    previousEndpoints[role] = prev;
                }

                foreach (var role in Roles)
                {
                    _backend.SetPersistedProcessEndpoint(pid, role, virtualSpeaker.Id);
                }

                routed.Add((pid, previousEndpoints));
            }
            catch
            {
                RestoreProcessDefaults(pid, previousEndpoints);
                if (isPrimary)
                {
                    foreach (var entry in routed)
                    {
                        RestoreProcessDefaults(entry.ProcessId, entry.PreviousEndpoints);
                    }
                    throw;
                }
            }
        }

        EnsureVirtualBusUnityGain(virtualSpeaker.Id);

        // Process loopback is endpoint-independent and remains the most reliable
        // capture path. Routing the process tree to the silent virtual speaker removes
        // local playback without changing what the process capture receives.
        return new ProcessRouteLease(this, process, routed);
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

    private void RestoreSystemDefaults(IReadOnlyDictionary<Role, string> endpoints)
    {
        lock (EndpointVolumeSyncGate) _savedPhysicalDefaultEndpointId = null;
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
        lock (EndpointVolumeSyncGate)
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
            finally
            {
                if (_mutedEndpointLeaseCounts.TryGetValue(endpointId, out var count))
                {
                    if (count <= 1) _mutedEndpointLeaseCounts.Remove(endpointId);
                    else _mutedEndpointLeaseCounts[endpointId] = count - 1;
                }
            }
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
                owner.DeleteRecoveryFile();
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
        IReadOnlyList<(int ProcessId, IReadOnlyDictionary<Role, string?> PreviousEndpoints)> routedProcesses) : ILocalOutputLease
    {
        private int _restored;
        public CaptureSelection CaptureSelection { get; } = captureSelection;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _restored, 1) == 0)
            {
                foreach (var (processId, previousEndpoints) in routedProcesses)
                {
                    owner.RestoreProcessDefaults(processId, previousEndpoints);
                }
            }
            return ValueTask.CompletedTask;
        }
    }

    internal sealed record VirtualSpeakerEndpoint(string Id, string FriendlyName);

    internal interface IWindowsAudioOutputBackend
    {
        VirtualSpeakerEndpoint? TryFindVirtualSpeaker();
        VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId);
        VirtualSpeakerEndpoint? TryFindFallbackPhysicalSpeaker();
        bool IsVirtualSpeakerEndpoint(string endpointId);
        void ClearStuckPerAppVirtualSpeakerBindings(Action<string>? log = null);
        IReadOnlyList<int> GetProcessTreeIds(int rootProcessId);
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

        public VirtualSpeakerEndpoint? TryFindFallbackPhysicalSpeaker()
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (GetVirtualSpeakerPriority(device.FriendlyName) < 0)
                    {
                        return new VirtualSpeakerEndpoint(device.ID, device.FriendlyName);
                    }
                }
            }

            return null;
        }

        public bool IsVirtualSpeakerEndpoint(string endpointId)
        {
            var endpoint = TryFindEndpointById(NormalizeEndpointId(endpointId));
            return endpoint is not null && GetVirtualSpeakerPriority(endpoint.FriendlyName) >= 0;
        }

        public void ClearStuckPerAppVirtualSpeakerBindings(Action<string>? log = null)
        {
            if (!OperatingSystem.IsWindows()) return;

            var virtualIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var enumerator = new MMDeviceEnumerator())
            {
                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    using (device)
                    {
                        if (GetVirtualSpeakerPriority(device.FriendlyName) >= 0)
                        {
                            virtualIds.Add(NormalizeEndpointId(device.ID));
                        }
                    }
                }
            }
            if (virtualIds.Count == 0) return;

            const string defaultEndpointKeyPath = @"Software\Microsoft\Multimedia\Audio\DefaultEndpoint";
            using var rootKey = Registry.CurrentUser.OpenSubKey(defaultEndpointKeyPath, writable: true);
            if (rootKey is null) return;

            var roleValueNames = new[] { "000_000", "001_000", "002_000" };
            foreach (var subKeyName in rootKey.GetSubKeyNames())
            {
                try
                {
                    using var subKey = rootKey.OpenSubKey(subKeyName, writable: true);
                    if (subKey is null) continue;

                    var matchedAny = false;
                    foreach (var valueName in roleValueNames)
                    {
                        if (subKey.GetValue(valueName) is string rawEndpoint &&
                            virtualIds.Contains(NormalizeEndpointId(rawEndpoint)))
                        {
                            matchedAny = true;
                            subKey.DeleteValue(valueName, throwOnMissingValue: false);
                            subKey.DeleteValue(valueName + "_p", throwOnMissingValue: false);
                        }
                    }

                    if (!matchedAny) continue;
                    var imagePath = subKey.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(imagePath)) continue;
                    var processName = Path.GetFileNameWithoutExtension(imagePath);
                    if (string.IsNullOrWhiteSpace(processName)) continue;

                    log?.Invoke($"Startup recovery cleared stuck virtual-speaker binding for app '{Path.GetFileName(imagePath)}'.");
                    foreach (var proc in Process.GetProcessesByName(processName))
                    {
                        using (proc)
                        {
                            if (proc.Id == Environment.ProcessId || proc.HasExited) continue;
                            foreach (var role in Roles)
                            {
                                try { WindowsAudioPolicy.SetPersistedDefaultEndpoint(proc.Id, role, null); }
                                catch { }
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort cleanup per registry entry.
                }
            }
        }

        public IReadOnlyList<int> GetProcessTreeIds(int rootProcessId) =>
            ProcessTreeHelper.GetProcessTreeIds(rootProcessId);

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
