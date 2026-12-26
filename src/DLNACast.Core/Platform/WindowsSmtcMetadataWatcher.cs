using Windows.Media.Control;

namespace DLNACast.Core.Platform;

public sealed record SmtcMediaMetadata(
    string Title,
    string Artist,
    string Album,
    string SourceAppId,
    int DurationMilliseconds);

/// <summary>
/// Watches Windows Global System Media Transport Controls (SMTC) for track metadata changes
/// so the host layer can push real-time song/artist/album/duration updates to MiPlay speakers.
/// Strictly confined to `Platform/`; never referenced by `rust/miplay-core`.
/// </summary>
public sealed class WindowsSmtcMetadataWatcher : IAsyncDisposable
{
    private readonly GlobalSystemMediaTransportControlsSessionManager _manager;
    private readonly Action<SmtcMediaMetadata> _onChanged;
    private readonly Lock _gate = new();
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private (string Title, string Artist, string Album, string SourceAppId)? _lastSent;
    private bool _disposed;

    private WindowsSmtcMetadataWatcher(
        GlobalSystemMediaTransportControlsSessionManager manager,
        Action<SmtcMediaMetadata> onChanged)
    {
        _manager = manager;
        _onChanged = onChanged;
        _manager.CurrentSessionChanged += OnCurrentSessionChanged;
        AttachSession(_manager.GetCurrentSession());
    }

    public static async Task<WindowsSmtcMetadataWatcher?> TryStartAsync(
        Action<SmtcMediaMetadata> onChanged,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager
                .RequestAsync()
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
            var watcher = new WindowsSmtcMetadataWatcher(manager, onChanged);
            _ = watcher.PublishCurrentAsync(cancellationToken);
            return watcher;
        }
        catch
        {
            return null;
        }
    }

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        AttachSession(sender.GetCurrentSession());
        _ = PublishCurrentAsync(CancellationToken.None);
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args) =>
        _ = PublishCurrentAsync(CancellationToken.None);

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        lock (_gate)
        {
            if (_currentSession is not null)
            {
                _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            }
            _currentSession = session;
            if (!_disposed && _currentSession is not null)
            {
                _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            }
        }
    }

    private async Task PublishCurrentAsync(CancellationToken cancellationToken)
    {
        GlobalSystemMediaTransportControlsSession? session;
        lock (_gate)
        {
            if (_disposed) return;
            session = _currentSession;
        }
        if (session is null) return;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (props is null) return;

            var title = props.Title?.Trim() ?? string.Empty;
            var artist = props.Artist?.Trim() ?? string.Empty;
            var album = props.AlbumTitle?.Trim() ?? string.Empty;
            var sourceAppId = session.SourceAppUserModelId?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
            {
                return;
            }

            var timeline = session.GetTimelineProperties();
            var durationSpan = timeline.EndTime - timeline.StartTime;
            var durationMs = durationSpan > TimeSpan.Zero
                ? (int)Math.Clamp(durationSpan.TotalMilliseconds, 0, int.MaxValue)
                : 0;

            var key = (title, artist, album, sourceAppId);
            lock (_gate)
            {
                if (_disposed || _lastSent == key) return;
                _lastSent = key;
            }

            _onChanged(new SmtcMediaMetadata(title, artist, album, sourceAppId, durationMs));
        }
        catch
        {
            // Ignore transient WinRT media session errors during app switches or teardown.
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            if (_currentSession is not null)
            {
                _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _currentSession = null;
            }
        }
        return ValueTask.CompletedTask;
    }
}
