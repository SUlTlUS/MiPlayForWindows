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
    public static CastEngine CreateDefault(AppSettingsStore? settingsStore = null)
    {
        var store = settingsStore ?? new AppSettingsStore();
        var logger = new AppLogger(store.BasePath);
        var audioCatalog = new AudioSourceCatalog();
        var discovery = new RendererDiscoveryService();
        var controller = new RendererController();
        var localOutputs = new SharedLocalOutputManager(new WindowsLocalOutputManager());

        return new CastEngine(
            audioCatalog,
            discovery,
            () => new CastCoordinator(
                audioCatalog,
                new RendererController(),
                new LiveStreamServer(),
                localOutputs),
            () => new MiPlaySystemAudioTransmitter(
                new MiPlayLegacySystemAudioSessionRunner(audioCatalog)),
            localOutputs,
            controller,
            store,
            logger,
            new WindowsAcousticLatencyTester(),
            ownsDiscovery: true,
            ownsController: true);
    }
}
