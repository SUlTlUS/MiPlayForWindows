using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Storage;

namespace DLNACast.Core.Engine;

public enum CastProtocol
{
    Dlna,
    MiPlay,
}

public enum CastSpeakerDisplayState
{
    Preparing,
    Connecting,
    AwaitingReceiver,
    Streaming,
    Paused,
    Recovering,
    Stopping,
    Error,
}

public sealed record ActiveCastSpeakerStatus(
    string Udn,
    string FriendlyName,
    CastProtocol Protocol,
    AudioChannelRoute ChannelRoute,
    CastSpeakerDisplayState DisplayState,
    string ProtocolSummary,
    int BufferedMilliseconds,
    int? ReceiverLatencyMilliseconds,
    int? BitrateKbps,
    long AccessUnits,
    long RtpFrames,
    long Overruns,
    long Underruns,
    string? LastError);

public sealed record CastTargetRequest(
    RendererDevice Renderer,
    AudioChannelRoute ChannelRoute = AudioChannelRoute.Stereo);

public sealed record CastTargetResult(
    string Udn,
    string RendererName,
    Exception? Error);

public sealed record CastEngineStateSnapshot(
    CastProtocol Protocol,
    bool IsCasting,
    bool IsSpeakerOnlyPlayback,
    double MiPlayTimeOffsetMilliseconds,
    bool IsMiPlayPaused,
    IReadOnlyList<string> ActiveMemberUdns,
    string? ActiveCodecSummary);

public sealed record DlnaDiagnosticsEventArgs(
    RendererDevice Renderer,
    CastDiagnostics Diagnostics);

public sealed record MiPlayDiagnosticsEventArgs(
    RendererDevice Renderer,
    MiPlayCastDiagnostics Diagnostics);

public sealed record MiPlayMemberStatus(
    RendererDevice Device,
    MiPlayCastDiagnostics Diagnostics,
    bool IsReceiverPaused);

public sealed record MiPlayMemberEventArgs(
    RendererDevice Renderer,
    AudioChannelRoute ChannelRoute,
    string Message,
    Exception? Error = null);

/// <summary>
/// UI-agnostic headless casting engine unifying DLNA and HyperOS-aligned MiPlay
/// session orchestration, multi-speaker grouping, hot audio source switching,
/// local-output routing, stall recovery, and acoustic latency testing.
/// </summary>
public interface ICastEngine : IAsyncDisposable
{
    CastEngineStateSnapshot State { get; }
    bool IsVirtualSpeakerAvailable { get; }
    string? PreferredSilentOutputEndpointId { get; set; }
    string? ResolvedVirtualSpeakerName { get; }
    IReadOnlyList<RendererDevice> Renderers { get; }
    IReadOnlyList<AudioSourceItem> AudioSources { get; }
    AppSettingsStore SettingsStore { get; }
    AppLogger Logger { get; }

    event EventHandler<CastEngineStateSnapshot>? StateChanged;
    event EventHandler<DlnaDiagnosticsEventArgs>? DlnaDiagnosticsChanged;
    event EventHandler<MiPlayDiagnosticsEventArgs>? MiPlayDiagnosticsChanged;
    event EventHandler<MiPlayMemberEventArgs>? MiPlayMemberRecovered;
    event EventHandler<MiPlayMemberEventArgs>? MiPlayMemberFailed;

    IReadOnlyList<AudioSourceItem> GetAudioSources(bool processMode);
    void RefreshAudioSources(bool processMode);
    Task<IReadOnlyList<RendererDevice>> DiscoverRenderersAsync(CancellationToken cancellationToken = default);

    Task<CastTargetResult[]> StartDlnaTargetsAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool speakerOnly,
        CancellationToken cancellationToken = default);

    Task<CastTargetResult[]> StartMiPlayGroupAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        MiPlayAudioCodecPreference codecPreference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        CancellationToken cancellationToken = default);

    Task<CastTargetResult[]> UpdateMiPlayGroupAsync(
        IReadOnlyList<CastTargetRequest> targets,
        CaptureSelection selection,
        bool speakerOnly,
        TimeSpan timeOffset,
        CancellationToken cancellationToken = default);

    Task<CastTargetResult> StartSingleTargetAsync(
        CastProtocol protocol,
        CastTargetRequest target,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool speakerOnly,
        TimeSpan miPlayTimeOffset,
        MiPlayAudioCodecPreference codecPreference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        CancellationToken cancellationToken = default);

    Task StopTargetAsync(string udn);
    Task StopAllAsync();

    Task SwitchAudioSourceWhileCastingAsync(
        CaptureSelection previousSelection,
        CaptureSelection nextSelection,
        bool speakerOnly,
        CancellationToken cancellationToken = default);

    Task SetSpeakerOnlyWhileCastingAsync(
        bool speakerOnly,
        CancellationToken cancellationToken = default);

    Task SetMiPlayTimeOffsetAsync(
        TimeSpan timeOffset,
        CancellationToken cancellationToken = default);

    Task<bool> ToggleMiPlayPlaybackAsync(CancellationToken cancellationToken = default);
    Task SetMiPlayPausedAsync(bool paused, CancellationToken cancellationToken = default);

    Task<int?> GetRendererVolumeAsync(RendererDevice device, CancellationToken cancellationToken = default);
    Task SetRendererVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken = default);

    bool HasActiveSession(string udn);
    bool HasActiveSharedMiPlaySession { get; }
    bool IsMiPlaySessionStreaming(string udn);
    bool CanToggleMiPlayPlayback();
    bool AreAllMiPlayControlsPaused();
    bool HasStreamingMiPlaySession();
    int GetActiveSessionCount();
    (CastDiagnostics[] Dlna, MiPlayCastDiagnostics[] MiPlay) GetActiveDiagnostics();
    IReadOnlyList<MiPlayCastDiagnostics> GetAllMiPlayDiagnostics();
    IReadOnlyList<MiPlayMemberStatus> GetMiPlayMemberStatuses();
    IReadOnlyList<ActiveCastSpeakerStatus> GetActiveSpeakerStatuses();
    IReadOnlyList<(RendererDevice Device, AudioChannelRoute ChannelRoute)> GetPendingMiPlayRejoins();
    void CopyAudioSpectrumLevels(Span<float> destination);

    Task<bool> TryRejoinPendingMiPlayMemberAsync(
        RendererDevice device,
        AudioChannelRoute channelRoute,
        CancellationToken cancellationToken = default);

    Task RecoverStalledMiPlayMemberAsync(
        RendererDevice device,
        Func<RendererDevice, AudioChannelRoute, bool> isStillAssigned,
        CancellationToken cancellationToken = default);

    Task<AcousticLatencyMeasurement> RunAcousticLatencyTestAsync(CancellationToken cancellationToken = default);
}
