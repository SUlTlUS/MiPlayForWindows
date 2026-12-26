using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace DLNACast.App.Services;

public enum AppUpdateCheckStatus
{
    NotInstalled,
    UpToDate,
    UpdateAvailable,
}

public sealed record AppUpdateCheckOutcome(
    AppUpdateCheckStatus Status,
    string? TargetVersion = null)
{
    public static AppUpdateCheckOutcome NotInstalled() => new(AppUpdateCheckStatus.NotInstalled);
    public static AppUpdateCheckOutcome UpToDate() => new(AppUpdateCheckStatus.UpToDate);
    public static AppUpdateCheckOutcome Available(string targetVersion) => new(AppUpdateCheckStatus.UpdateAvailable, targetVersion);
}

public sealed class AppUpdateService
{
    public const string GitHubRepoUrl = "https://github.com/SUlTlUS/MiPlayForWindows";

    private readonly UpdateManager _updateManager;
    private UpdateInfo? _pendingUpdate;

    public AppUpdateService()
    {
        var source = new GithubSource(GitHubRepoUrl, accessToken: null, prerelease: false);
        _updateManager = new UpdateManager(source);
    }

    public bool IsInstalled => _updateManager.IsInstalled;

    public string CurrentVersionText
    {
        get
        {
            if (_updateManager.CurrentVersion is { } current)
            {
                return current.ToString();
            }

            var info = typeof(App).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plusIndex = info.IndexOf('+');
                return plusIndex >= 0 ? info[..plusIndex] : info;
            }

            return typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        }
    }

    public async Task<AppUpdateCheckOutcome> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsInstalled)
        {
            _pendingUpdate = null;
            return AppUpdateCheckOutcome.NotInstalled();
        }

        var update = await _updateManager.CheckForUpdatesAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (update is null)
        {
            _pendingUpdate = null;
            return AppUpdateCheckOutcome.UpToDate();
        }

        _pendingUpdate = update;
        return AppUpdateCheckOutcome.Available(update.TargetFullRelease.Version.ToString());
    }

    public async Task DownloadPendingUpdateAsync(
        Action<int> progress,
        CancellationToken cancellationToken = default)
    {
        var update = _pendingUpdate
            ?? throw new InvalidOperationException("No pending update is available to download.");
        await _updateManager.DownloadUpdatesAsync(update, progress, cancellationToken).ConfigureAwait(false);
    }

    public void ApplyUpdateAndRestart()
    {
        var update = _pendingUpdate
            ?? throw new InvalidOperationException("No downloaded update is available to apply.");
        _updateManager.ApplyUpdatesAndRestart(update);
    }
}
