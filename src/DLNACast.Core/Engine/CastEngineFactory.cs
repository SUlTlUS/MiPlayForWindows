using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Dlna;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Storage;
using DLNACast.Core.Streaming;

namespace DLNACast.Core.Engine;

/// <summary>
/// Composition root for creating a fully wired, UI-agnostic <see cref="CastEngine"/>.
/// </summary>
public static class CastEngineFactory
{
    public static CastEngine CreateDefault(
        AppSettingsStore? settingsStore = null,
        bool? useRustMiPlayCore = null)
    {
        var store = settingsStore ?? new AppSettingsStore();
        var loadedSettings = store.LoadAsync().GetAwaiter().GetResult();
        var enableRust = useRustMiPlayCore ?? loadedSettings.UseRustMiPlayCore;
        var logger = new AppLogger(store.BasePath);
        var audioCatalog = new AudioSourceCatalog();
        var discovery = new RendererDiscoveryService();
        var controller = new RendererController();
        var localOutputs = new SharedLocalOutputManager(new WindowsLocalOutputManager())
        {
            PreferredSilentOutputEndpointId = loadedSettings.SilentOutputEndpointId,
        };

        return new CastEngine(
            audioCatalog,
            discovery,
            () => new CastCoordinator(
                audioCatalog,
                new RendererController(),
                enableRust && MiPlayRustCore.IsAvailable ? new RustLiveStreamServer() : new LiveStreamServer(),
                localOutputs),
            () => new MiPlaySystemAudioTransmitter(
                enableRust && MiPlayRustCore.IsAvailable
                    ? new MiPlayRustSessionRunner(
                        audioCatalog,
                        advertiseV2: true,
                        preference: MiPlayAudioCodecPreference.AutoPreferLowLatency)
                    : new MiPlayLegacySystemAudioSessionRunner(audioCatalog)),
            localOutputs,
            controller,
            store,
            logger,
            new WindowsAcousticLatencyTester(),
            ownsDiscovery: true,
            ownsController: true);
    }
}
