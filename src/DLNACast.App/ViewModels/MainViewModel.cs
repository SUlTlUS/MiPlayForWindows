using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using DLNACast.App.Commands;
using DLNACast.App.Localization;
using DLNACast.App.Services;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Collections;
using DLNACast.Core.Engine;
using DLNACast.Core.Localization;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Platform;
using DLNACast.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DLNACast.App.ViewModels;

/// <summary>
/// Thin WinUI presentation layer over the headless <see cref="ICastEngine"/>.
/// Owns only UI state, commands, DispatcherQueue marshaling, and localized display formatting.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly BulkObservableCollection<RendererItemViewModel> _renderers = [];
    private readonly ICastEngine _engine;
    private readonly IRendererController _rendererVolumeAdapter;
    private readonly DispatcherQueue _dispatcher;
    private readonly NetworkProfileService _networkProfiles = new();
    private readonly AppUpdateService _updateService = new();
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    private readonly SemaphoreSlim _selectionGate = new(1, 1);
    private readonly SemaphoreSlim _settingsSaveGate = new(1, 1);
    private readonly ConcurrentDictionary<IPAddress, bool> _miPlaySupportCache = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherQueueTimer _castDurationTimer;
    private readonly Stopwatch _castDurationStopwatch = new();

    public const string VbCableDownloadUrl = "https://vb-audio.com/Cable/";

    private AudioSourceItem? _selectedSource;
    private AudioSourceItem? _selectedSilentOutputOption;
    private bool _suppressSilentOutputEvents;
    private bool _isProcessMode;
    private bool _isStereoSplitMode;
    private bool _isSpeakerOnlyPlayback = true;
    private bool _launchAtStartup;
    private int _miPlayTimeOffsetMilliseconds;
    private int _lastNonZeroMiPlayTimeOffsetMilliseconds = 200;
    private CancellationTokenSource? _timeOffsetApplyCts;
    private bool _isBusy;
    private bool _isPrivateNetwork;
    private string _networkSummary = SystemLanguage.Select("正在检查网络…", "Checking the network…");
    private string _statusText = SystemLanguage.Select("正在初始化…", "Initializing…");
    private string _profileText = SystemLanguage.Select("未连接", "Not connected");
    private string _castDurationText = "00:00";
    private string _speakerPlaybackStatusText = string.Empty;
    private string _diagnosticsText = string.Empty;
    private string _castSummarySubtitleText = string.Empty;
    private string _summarySpeakersValue = "0";
    private string _summaryBufferValue = "--";
    private string _summaryLatencyValue = "--";
    private string _summaryDropsValue = "0 / 0";
    private string _errorText = string.Empty;
    private AppSettings _settings = new();
    private Task? _periodicRefresh;
    private DateTimeOffset _nextDiagnosticsLogAt;
    private readonly Dictionary<string, DateTimeOffset> _nextMiPlayDiagnosticsLogAtByUdn = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressSelectionEvents;
    private bool _updatingStereoMasterVolume;
    private double _stereoMasterVolume = 30;
    private int _stereoSelectionRevision;
    private long _stopGeneration;
    private bool _isInitialized;
    private bool _isMiPlayPlaybackControlBusy;
    private bool _isCheckingForUpdates;
    private bool _isDownloadingUpdate;
    private bool _hasAvailableUpdate;
    private bool _isUpdateReadyToRestart;
    private int _updateDownloadProgress;
    private string _updateBannerMessage = string.Empty;
    private string? _availableUpdateVersion;

    public MainViewModel(ICastEngine engine, DispatcherQueue dispatcher)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _rendererVolumeAdapter = new EngineRendererVolumeAdapter(_engine);

        _engine.DlnaDiagnosticsChanged += OnEngineDlnaDiagnosticsChanged;
        _engine.MiPlayDiagnosticsChanged += OnEngineMiPlayDiagnosticsChanged;
        _engine.MiPlayMemberRecovered += OnEngineMiPlayMemberRecovered;
        _engine.MiPlayMemberFailed += OnEngineMiPlayMemberFailed;

        _castDurationTimer = dispatcher.CreateTimer();
        _castDurationTimer.Interval = TimeSpan.FromSeconds(1);
        _castDurationTimer.IsRepeating = true;
        _castDurationTimer.Tick += OnCastDurationTimerTick;

        RefreshRenderersCommand = new AsyncRelayCommand(RefreshRenderersAsync, () => !IsBusy);
        RefreshSourcesCommand = new RelayCommand(RefreshSources, () => !IsBusy);
        RefreshNetworkCommand = new RelayCommand(RefreshNetworkStatus);
        OpenNetworkSettingsCommand = new RelayCommand(OpenNetworkSettings);
        OpenVbCableDownloadCommand = new RelayCommand(OpenVbCableDownload);
        CheckForUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(userInitiated: true), () => !IsCheckingForUpdates && !IsDownloadingUpdate);
        DownloadUpdateCommand = new AsyncRelayCommand(DownloadUpdateAsync, () => HasAvailableUpdate && !IsDownloadingUpdate && !IsUpdateReadyToRestart);
        RestartToUpdateCommand = new AsyncRelayCommand(RestartToUpdateAsync, () => IsUpdateReadyToRestart);
        DismissUpdateBannerCommand = new RelayCommand(DismissUpdateBanner);
        DismissErrorCommand = new RelayCommand(() => ErrorText = string.Empty);
        ToggleMiPlayPlaybackCommand = new AsyncRelayCommand(
            ToggleMiPlayPlaybackAsync,
            CanToggleMiPlayPlayback);
    }

    public event EventHandler? VirtualDriverInstallPromptRequested;

    public ObservableCollection<RendererItemViewModel> Renderers => _renderers;
    public ObservableCollection<AudioSourceItem> Sources { get; } = [];
    public ObservableCollection<AudioSourceItem> SilentOutputOptions { get; } = [];
    public ObservableCollection<ActiveCastSpeakerItemViewModel> ActiveCastSpeakers { get; } = [];
    public UiText Text { get; } = new();
    public AsyncRelayCommand RefreshRenderersCommand { get; }
    public RelayCommand RefreshSourcesCommand { get; }
    public RelayCommand RefreshNetworkCommand { get; }
    public RelayCommand OpenNetworkSettingsCommand { get; }
    public RelayCommand OpenVbCableDownloadCommand { get; }
    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public AsyncRelayCommand DownloadUpdateCommand { get; }
    public AsyncRelayCommand RestartToUpdateCommand { get; }
    public RelayCommand DismissUpdateBannerCommand { get; }
    public RelayCommand DismissErrorCommand { get; }
    public AsyncRelayCommand ToggleMiPlayPlaybackCommand { get; }

    public AudioSourceItem? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (EqualityComparer<AudioSourceItem?>.Default.Equals(_selectedSource, value) || IsBusy) return;
            if (IsCasting && value is not null)
            {
                _ = SwitchAudioSourceWhileCastingAsync(_isProcessMode, value, () => SetSelectedSource(value));
                return;
            }
            SetSelectedSource(value);
        }
    }

    public bool IsProcessMode
    {
        get => _isProcessMode;
        set
        {
            if (value == _isProcessMode || IsBusy) return;
            if (IsCasting)
            {
                BeginProcessModeSwitch(value);
                return;
            }
            SetProcessMode(value);
        }
    }

    public bool CanUseProcessCapture => !IsBusy;
    public bool CanUseSpeakerOnlyPlayback => !IsBusy;
    public bool CanUseStereoSplit => !IsBusy;
    public string AppVersionText => $"v{_updateService.CurrentVersionText}";

    public bool IsMiPlayTimeOffsetEnabled
    {
        get => _miPlayTimeOffsetMilliseconds > 0;
        set
        {
            if (value == IsMiPlayTimeOffsetEnabled) return;
            _miPlayTimeOffsetMilliseconds = value
                ? Math.Clamp(_lastNonZeroMiPlayTimeOffsetMilliseconds, 100, 1_000)
                : 0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MiPlayTimeOffsetSliderVisibility));
            OnPropertyChanged(nameof(MiPlayTimeOffsetMilliseconds));
            OnPropertyChanged(nameof(MiPlayTimeOffsetValueText));
            ScheduleApplyMiPlayTimeOffset(_miPlayTimeOffsetMilliseconds);
        }
    }

    public Visibility MiPlayTimeOffsetSliderVisibility =>
        IsMiPlayTimeOffsetEnabled ? Visibility.Visible : Visibility.Collapsed;

    public double MiPlayTimeOffsetMilliseconds
    {
        get => IsMiPlayTimeOffsetEnabled ? _miPlayTimeOffsetMilliseconds : _lastNonZeroMiPlayTimeOffsetMilliseconds;
        set
        {
            var clamped = Math.Clamp((int)Math.Round(value), 100, 1_000);
            _lastNonZeroMiPlayTimeOffsetMilliseconds = clamped;
            if (!IsMiPlayTimeOffsetEnabled) return;
            if (_miPlayTimeOffsetMilliseconds == clamped) return;
            _miPlayTimeOffsetMilliseconds = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MiPlayTimeOffsetValueText));
            ScheduleApplyMiPlayTimeOffset(clamped);
        }
    }

    public string MiPlayTimeOffsetValueText => _miPlayTimeOffsetMilliseconds == 0
        ? SystemLanguage.Select("0 ms · 极低延迟直通", "0 ms · Pass-through")
        : SystemLanguage.Select($"{_miPlayTimeOffsetMilliseconds} ms · 时钟同步", $"{_miPlayTimeOffsetMilliseconds} ms · Clock sync");

    private void ScheduleApplyMiPlayTimeOffset(int milliseconds)
    {
        var previous = Interlocked.Exchange(ref _timeOffsetApplyCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
        if (!_isInitialized) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _timeOffsetApplyCts = cts;
        _ = ApplyMiPlayTimeOffsetAsync(milliseconds, cts.Token);
    }

    private async Task ApplyMiPlayTimeOffsetAsync(int milliseconds, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(150, cancellationToken);
            await _settingsSaveGate.WaitAsync(cancellationToken);
            try
            {
                _settings = _settings with { MiPlayTimeOffsetMilliseconds = milliseconds };
                await _engine.SettingsStore.SaveAsync(_settings, cancellationToken);
            }
            finally
            {
                _settingsSaveGate.Release();
            }
            await _engine.SetMiPlayTimeOffsetAsync(TimeSpan.FromMilliseconds(milliseconds), cancellationToken);
            _engine.Logger.Info($"TIME_OFFSET updated: {milliseconds} ms (casting={IsCasting})");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _engine.Logger.Error($"Failed to apply MiPlay TIME_OFFSET ({milliseconds} ms)", ex);
        }
    }

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set
        {
            if (!SetField(ref _isCheckingForUpdates, value)) return;
            OnPropertyChanged(nameof(CheckForUpdatesButtonText));
            CheckForUpdatesCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (!SetField(ref _isDownloadingUpdate, value)) return;
            OnPropertyChanged(nameof(UpdateProgressVisibility));
            OnPropertyChanged(nameof(DownloadUpdateButtonVisibility));
            CheckForUpdatesCommand.RaiseCanExecuteChanged();
            DownloadUpdateCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasAvailableUpdate
    {
        get => _hasAvailableUpdate;
        private set
        {
            if (!SetField(ref _hasAvailableUpdate, value)) return;
            OnPropertyChanged(nameof(DownloadUpdateButtonVisibility));
            DownloadUpdateCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsUpdateReadyToRestart
    {
        get => _isUpdateReadyToRestart;
        private set
        {
            if (!SetField(ref _isUpdateReadyToRestart, value)) return;
            OnPropertyChanged(nameof(DownloadUpdateButtonVisibility));
            OnPropertyChanged(nameof(RestartToUpdateButtonVisibility));
            RestartToUpdateCommand.RaiseCanExecuteChanged();
            DownloadUpdateCommand.RaiseCanExecuteChanged();
        }
    }

    public int UpdateDownloadProgress
    {
        get => _updateDownloadProgress;
        private set => SetField(ref _updateDownloadProgress, value);
    }

    public string UpdateBannerMessage
    {
        get => _updateBannerMessage;
        private set
        {
            if (!SetField(ref _updateBannerMessage, value)) return;
            OnPropertyChanged(nameof(UpdateBannerVisibility));
        }
    }

    public string CheckForUpdatesButtonText => IsCheckingForUpdates
        ? Text.CheckingForUpdates
        : Text.CheckForUpdates;

    public Visibility UpdateBannerVisibility =>
        string.IsNullOrWhiteSpace(UpdateBannerMessage) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility UpdateProgressVisibility =>
        IsDownloadingUpdate ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DownloadUpdateButtonVisibility =>
        HasAvailableUpdate && !IsDownloadingUpdate && !IsUpdateReadyToRestart ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RestartToUpdateButtonVisibility =>
        IsUpdateReadyToRestart ? Visibility.Visible : Visibility.Collapsed;
    public bool IsVirtualSpeakerAvailable => _engine.IsVirtualSpeakerAvailable;
    public void CopyAudioSpectrumLevels(Span<float> destination) => _engine.CopyAudioSpectrumLevels(destination);
    public Visibility VirtualDriverInstallBannerVisibility => IsProcessMode && !IsVirtualSpeakerAvailable ? Visibility.Visible : Visibility.Collapsed;

    public AudioSourceItem? SelectedSilentOutputOption
    {
        get => _selectedSilentOutputOption;
        set
        {
            if (EqualityComparer<AudioSourceItem?>.Default.Equals(_selectedSilentOutputOption, value)) return;
            _selectedSilentOutputOption = value;
            OnPropertyChanged();
            if (_suppressSilentOutputEvents) return;
            var endpointId = string.IsNullOrEmpty(value?.Id) ? null : value.Id;
            _engine.PreferredSilentOutputEndpointId = endpointId;
            _settings = _settings with { SilentOutputEndpointId = endpointId };
            if (_isInitialized) _ = SaveSettingsAsync(_settings, "silent-output");
            UpdateProcessSpeakerOnlyDriverNotice();
        }
    }

    public string SilentOutputStatusText => _engine.ResolvedVirtualSpeakerName is { Length: > 0 } name
        ? SystemLanguage.Select($"当前静默路由：{name}", $"Active silent route: {name}")
        : string.Empty;

    public Visibility SilentOutputStatusVisibility =>
        IsProcessMode && !string.IsNullOrWhiteSpace(SilentOutputStatusText) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MiPlayPlaybackControlVisibility => IsCasting && _engine.GetMiPlayMemberStatuses().Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AudioSourceSelectorVisibility => IsProcessMode ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NormalRendererListVisibility => IsStereoSplitMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility StereoRendererListsVisibility => IsStereoSplitMode ? Visibility.Visible : Visibility.Collapsed;
    public string LeftChannelText => SystemLanguage.Select("左声道", "Left channel");
    public string RightChannelText => SystemLanguage.Select("右声道", "Right channel");
    public string StereoMasterVolumeText => $"{StereoMasterVolume:F0}%";
    public string StereoMasterVolumeLabel => SystemLanguage.Select("总音量", "Master volume");
    public string StereoMasterVolumeAutomationName => SystemLanguage.Select("总音量", "Master volume");

    public bool CanAdjustStereoMasterVolume
    {
        get
        {
            var assigned = GetVolumeTargets();
            if (assigned.Length == 0 || assigned.Any(r => !r.CanControlVolume)) return false;
            return !IsStereoSplitMode || (assigned.Any(r => r.IsLeftChannel) && assigned.Any(r => r.IsRightChannel));
        }
    }

    public double StereoMasterVolume
    {
        get => _stereoMasterVolume;
        set
        {
            var requested = Math.Clamp(value, 0, 100);
            if (_updatingStereoMasterVolume || !CanAdjustStereoMasterVolume)
            {
                SetStereoMasterVolume(requested);
                return;
            }

            var assigned = GetVolumeTargets();
            var currentMaster = assigned.Max(r => r.Volume);
            var scale = currentMaster <= double.Epsilon ? 0 : requested / currentMaster;

            _updatingStereoMasterVolume = true;
            try
            {
                SetStereoMasterVolume(requested);
                foreach (var renderer in assigned)
                {
                    renderer.Volume = currentMaster <= double.Epsilon
                        ? requested
                        : Math.Clamp(renderer.Volume * scale, 0, 100);
                }
            }
            finally
            {
                _updatingStereoMasterVolume = false;
            }
        }
    }

    public bool IsStereoSplitMode
    {
        get => _isStereoSplitMode;
        set
        {
            if (value == _isStereoSplitMode || IsBusy) return;
            if (IsCasting)
            {
                _ = StopCastingThenApplyAsync(() => SetStereoSplitMode(value));
                return;
            }
            SetStereoSplitMode(value);
        }
    }

    public bool IsSpeakerOnlyPlayback
    {
        get => _isSpeakerOnlyPlayback;
        set
        {
            if (value == _isSpeakerOnlyPlayback || IsBusy) return;
            if (IsCasting)
            {
                _ = SetSpeakerOnlyPlaybackWhileCastingAsync(value);
                return;
            }
            SetSpeakerOnlyPlayback(value);
        }
    }

    public bool IsSystemMode
    {
        get => !IsProcessMode;
        set { if (value) IsProcessMode = false; }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetField(ref _isBusy, value)) return;
            RefreshRenderersCommand.RaiseCanExecuteChanged();
            RefreshSourcesCommand.RaiseCanExecuteChanged();
            ToggleMiPlayPlaybackCommand.RaiseCanExecuteChanged();
            foreach (var renderer in Renderers) renderer.IsSelectionEnabled = !value;
            OnPropertyChanged(nameof(CanUseProcessCapture));
            OnPropertyChanged(nameof(CanUseSpeakerOnlyPlayback));
            OnPropertyChanged(nameof(CanUseStereoSplit));
        }
    }

    public bool IsCasting => _engine.State.IsCasting;
    public bool IsPrivateNetwork { get => _isPrivateNetwork; private set => SetField(ref _isPrivateNetwork, value); }
    public string NetworkSummary { get => _networkSummary; private set => SetField(ref _networkSummary, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string ProfileText { get => _profileText; private set => SetField(ref _profileText, value); }

    public bool IsMiPlayPlaybackControlBusy
    {
        get => _isMiPlayPlaybackControlBusy;
        private set
        {
            if (!SetField(ref _isMiPlayPlaybackControlBusy, value)) return;
            OnPropertyChanged(nameof(MiPlayPlaybackControlIconVisibility));
            OnPropertyChanged(nameof(MiPlayPlaybackControlProgressVisibility));
            ToggleMiPlayPlaybackCommand.RaiseCanExecuteChanged();
        }
    }

    public string MiPlayPlaybackControlText => _engine.AreAllMiPlayControlsPaused()
        ? SystemLanguage.Select("继续", "Resume")
        : SystemLanguage.Select("暂停", "Pause");
    public string MiPlayPlaybackControlToolTip => _engine.AreAllMiPlayControlsPaused()
        ? SystemLanguage.Select("继续当前 MiPlay 音箱播放", "Resume the current MiPlay speakers")
        : SystemLanguage.Select("暂停当前 MiPlay 音箱播放", "Pause the current MiPlay speakers");
    public string MiPlayPlaybackControlGlyph => _engine.AreAllMiPlayControlsPaused() ? "\uE768" : "\uE769";
    public Visibility MiPlayPlaybackControlIconVisibility => IsMiPlayPlaybackControlBusy ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MiPlayPlaybackControlProgressVisibility => IsMiPlayPlaybackControlBusy ? Visibility.Visible : Visibility.Collapsed;
    public string CastDurationText { get => _castDurationText; private set => SetField(ref _castDurationText, value); }

    public string SpeakerPlaybackStatusText
    {
        get => _speakerPlaybackStatusText;
        private set
        {
            if (!SetField(ref _speakerPlaybackStatusText, value)) return;
            OnPropertyChanged(nameof(SpeakerPlaybackStatusVisibility));
        }
    }

    private string SelectedTransportProfileText => SystemLanguage.Select("未连接", "Not connected");

    public string DiagnosticsText
    {
        get => _diagnosticsText;
        private set
        {
            if (!SetField(ref _diagnosticsText, value)) return;
            OnPropertyChanged(nameof(DiagnosticsVisibility));
        }
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (!SetField(ref _errorText, value)) return;
            OnPropertyChanged(nameof(ErrorVisibility));
        }
    }

    public Visibility DiagnosticsVisibility => string.IsNullOrWhiteSpace(DiagnosticsText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SpeakerPlaybackStatusVisibility => string.IsNullOrWhiteSpace(SpeakerPlaybackStatusText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ActiveCastSpeakersVisibility => ActiveCastSpeakers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string CastSummarySubtitleText
    {
        get => _castSummarySubtitleText;
        private set
        {
            if (!SetField(ref _castSummarySubtitleText, value)) return;
            OnPropertyChanged(nameof(CastSummarySubtitleVisibility));
        }
    }

    public Visibility CastSummarySubtitleVisibility =>
        string.IsNullOrWhiteSpace(CastSummarySubtitleText) ? Visibility.Collapsed : Visibility.Visible;

    public string SummarySpeakersValue
    {
        get => _summarySpeakersValue;
        private set => SetField(ref _summarySpeakersValue, value);
    }

    public string SummaryBufferValue
    {
        get => _summaryBufferValue;
        private set => SetField(ref _summaryBufferValue, value);
    }

    public string SummaryLatencyValue
    {
        get => _summaryLatencyValue;
        private set => SetField(ref _summaryLatencyValue, value);
    }

    public string SummaryDropsValue
    {
        get => _summaryDropsValue;
        private set => SetField(ref _summaryDropsValue, value);
    }
    public Visibility ErrorVisibility => string.IsNullOrWhiteSpace(ErrorText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CastingStatusVisibility => IsCasting ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InactiveStatusVisibility => IsCasting ? Visibility.Collapsed : Visibility.Visible;
    public int SelectedRendererCount => IsStereoSplitMode
        ? Renderers.Count(r => r.IsLeftChannel || r.IsRightChannel)
        : Renderers.Count(r => r.IsSelected);
    public bool HasNoRenderers => Renderers.Count == 0;

    public string RendererSelectionText
    {
        get
        {
            if (IsStereoSplitMode)
            {
                var leftCount = Renderers.Count(r => r.IsLeftChannel);
                var rightCount = Renderers.Count(r => r.IsRightChannel);
                if (leftCount == 0) return SystemLanguage.Select("请为左声道选择至少一台音箱", "Select at least one speaker for the left channel");
                if (rightCount == 0) return SystemLanguage.Select("请为右声道选择至少一台音箱", "Select at least one speaker for the right channel");
                return SystemLanguage.Select($"左声道 {leftCount} 台 · 右声道 {rightCount} 台", $"Left {leftCount} · Right {rightCount}");
            }

            return SelectedRendererCount == 0
                ? SystemLanguage.Select("勾选音箱即可开始投送", "Select a speaker to start casting")
                : SystemLanguage.Select(
                    $"正在向 {SelectedRendererCount} 台音箱投送",
                    SelectedRendererCount == 1 ? "Casting to 1 speaker" : $"Casting to {SelectedRendererCount} speakers");
        }
    }

    public bool LaunchAtStartup
    {
        get => _launchAtStartup;
        set
        {
            if (value == _launchAtStartup) return;
            if (!DLNACast.Core.Platform.WindowsStartupManager.SetEnabled(value, startMinimized: true))
            {
                OnPropertyChanged();
                return;
            }
            _launchAtStartup = value;
            OnPropertyChanged();
            _settings = _settings with { LaunchAtStartup = value };
            _engine.Logger.Info($"Action: LaunchAtStartup -> {value}");
            if (_isInitialized) _ = SaveSettingsAsync(_settings, "launch-at-startup");
        }
    }

    public async Task InitializeAsync()
    {
        _settings = await _engine.SettingsStore.LoadAsync(_lifetime.Token);
        _engine.PreferredSilentOutputEndpointId = _settings.SilentOutputEndpointId;
        _isSpeakerOnlyPlayback = _settings.SpeakerOnlyPlayback;
        OnPropertyChanged(nameof(IsSpeakerOnlyPlayback));
        _launchAtStartup = DLNACast.Core.Platform.WindowsStartupManager.IsEnabled();
        OnPropertyChanged(nameof(LaunchAtStartup));
        var loadedOffset = Math.Clamp(_settings.MiPlayTimeOffsetMilliseconds, 0, 1_000);
        if (loadedOffset > 0)
        {
            if (loadedOffset < 100) loadedOffset = 100;
            _lastNonZeroMiPlayTimeOffsetMilliseconds = loadedOffset;
        }
        _miPlayTimeOffsetMilliseconds = loadedOffset;
        OnPropertyChanged(nameof(IsMiPlayTimeOffsetEnabled));
        OnPropertyChanged(nameof(MiPlayTimeOffsetSliderVisibility));
        OnPropertyChanged(nameof(MiPlayTimeOffsetMilliseconds));
        OnPropertyChanged(nameof(MiPlayTimeOffsetValueText));
        await _engine.SetMiPlayTimeOffsetAsync(TimeSpan.FromMilliseconds(_miPlayTimeOffsetMilliseconds), _lifetime.Token);
        IsProcessMode = string.Equals(_settings.CaptureMode, "Process", StringComparison.OrdinalIgnoreCase);
        _isInitialized = true;
        RefreshNetworkStatus();
        RefreshSilentOutputOptions();
        RefreshSources();
        await RefreshRenderersAsync();
        _periodicRefresh = PeriodicRefreshAsync(_lifetime.Token);
        if (_updateService.IsInstalled)
        {
            _ = CheckForUpdatesOnStartupAsync();
        }
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _lifetime.Token);
            await CheckForUpdatesAsync(userInitiated: false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate) return;
        IsCheckingForUpdates = true;
        try
        {
            var outcome = await _updateService.CheckForUpdatesAsync(_lifetime.Token);
            await RunOnUiAsync(() =>
            {
                switch (outcome.Status)
                {
                    case AppUpdateCheckStatus.NotInstalled:
                        if (userInitiated)
                        {
                            HasAvailableUpdate = false;
                            IsUpdateReadyToRestart = false;
                            UpdateBannerMessage = Text.UpdateDevBuildHint;
                        }
                        break;
                    case AppUpdateCheckStatus.UpToDate:
                        HasAvailableUpdate = false;
                        IsUpdateReadyToRestart = false;
                        if (userInitiated)
                        {
                            UpdateBannerMessage = Text.UpdateUpToDate;
                        }
                        break;
                    case AppUpdateCheckStatus.UpdateAvailable:
                        _availableUpdateVersion = outcome.TargetVersion;
                        HasAvailableUpdate = true;
                        IsUpdateReadyToRestart = false;
                        UpdateBannerMessage = SystemLanguage.Select(
                            $"发现新版本 v{outcome.TargetVersion}（当前 {AppVersionText}），可下载并在重启后自动更新。",
                            $"New version v{outcome.TargetVersion} available (current {AppVersionText}).");
                        break;
                }
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _engine.Logger.Error(SystemLanguage.Select("检查更新失败", "Failed to check for updates"), ex);
            if (userInitiated)
            {
                await RunOnUiAsync(() =>
                {
                    UpdateBannerMessage = SystemLanguage.Select(
                        $"检查更新失败：{ex.Message}",
                        $"Failed to check for updates: {ex.Message}");
                });
            }
        }
        finally
        {
            await RunOnUiAsync(() => IsCheckingForUpdates = false);
        }
    }

    private async Task DownloadUpdateAsync()
    {
        if (!HasAvailableUpdate || IsDownloadingUpdate) return;
        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;
        UpdateBannerMessage = SystemLanguage.Select(
            $"正在下载 v{_availableUpdateVersion}… 0%",
            $"Downloading v{_availableUpdateVersion}… 0%");
        try
        {
            await _updateService.DownloadPendingUpdateAsync(percent =>
            {
                _ = RunOnUiAsync(() =>
                {
                    UpdateDownloadProgress = Math.Clamp(percent, 0, 100);
                    UpdateBannerMessage = SystemLanguage.Select(
                        $"正在下载 v{_availableUpdateVersion}… {UpdateDownloadProgress}%",
                        $"Downloading v{_availableUpdateVersion}… {UpdateDownloadProgress}%");
                });
            }, _lifetime.Token);

            await RunOnUiAsync(() =>
            {
                UpdateDownloadProgress = 100;
                IsUpdateReadyToRestart = true;
                UpdateBannerMessage = SystemLanguage.Select(
                    $"v{_availableUpdateVersion} 已下载完成，点击“重启并更新”即可完成升级。",
                    $"v{_availableUpdateVersion} is ready. Click \"Restart to update\" to finish.");
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _engine.Logger.Error(SystemLanguage.Select("下载更新失败", "Failed to download update"), ex);
            await RunOnUiAsync(() =>
            {
                UpdateBannerMessage = SystemLanguage.Select(
                    $"下载更新失败：{ex.Message}",
                    $"Failed to download update: {ex.Message}");
            });
        }
        finally
        {
            await RunOnUiAsync(() => IsDownloadingUpdate = false);
        }
    }

    private async Task RestartToUpdateAsync()
    {
        if (!IsUpdateReadyToRestart) return;
        try
        {
            if (IsCasting)
            {
                await _engine.StopAllAsync();
            }
            _updateService.ApplyUpdateAndRestart();
        }
        catch (Exception ex)
        {
            _engine.Logger.Error(SystemLanguage.Select("应用更新并重启失败", "Failed to apply update and restart"), ex);
            UpdateBannerMessage = SystemLanguage.Select(
                $"更新安装失败：{ex.Message}",
                $"Failed to apply update: {ex.Message}");
        }
    }

    private void DismissUpdateBanner()
    {
        if (IsDownloadingUpdate) return;
        UpdateBannerMessage = string.Empty;
    }

    public async Task<bool> ExportLogsAsync(string destinationZipPath)
    {
        try
        {
            var snapshot = BuildDiagnosticSnapshot();
            await Task.Run(
                () => _engine.Logger.ExportDiagnosticArchive(destinationZipPath, _updateService.CurrentVersionText, snapshot),
                _lifetime.Token);
            var fileName = Path.GetFileName(destinationZipPath);
            StatusText = SystemLanguage.Select($"已导出日志：{fileName}", $"Logs exported: {fileName}");
            _engine.Logger.Info(SystemLanguage.Select(
                $"已导出诊断日志：{destinationZipPath}",
                $"Exported diagnostic logs: {destinationZipPath}"));
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            _engine.Logger.Error(SystemLanguage.Select("导出日志失败", "Failed to export logs"), ex);
            return false;
        }
    }

    private string BuildDiagnosticSnapshot()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== State ===");
        sb.AppendLine($"CapturedAt: {DateTimeOffset.Now:O}");
        sb.AppendLine($"AppVersion: {AppVersionText}");
        sb.AppendLine($"IsCasting: {IsCasting}");
        sb.AppendLine($"CaptureMode: {(IsProcessMode ? "Process" : "SystemMix")}");
        sb.AppendLine($"StereoSplit: {IsStereoSplitMode}");
        sb.AppendLine($"SpeakerOnly: {IsSpeakerOnlyPlayback}");
        sb.AppendLine($"TimeOffsetMs: {_miPlayTimeOffsetMilliseconds}");
        sb.AppendLine($"SelectedSource: {SelectedSource?.DisplayName ?? "(none)"}");
        sb.AppendLine($"StatusText: {StatusText}");
        if (!string.IsNullOrWhiteSpace(ErrorText))
        {
            sb.AppendLine($"ErrorText: {ErrorText}");
        }

        sb.AppendLine();
        sb.AppendLine("=== Network & Firewall ===");
        sb.AppendLine($"IsPrivateNetwork: {IsPrivateNetwork}");
        sb.AppendLine($"NetworkSummary: {NetworkSummary}");
        try
        {
            var fw = WindowsFirewallHelper.InspectCurrentProcessInboundRules();
            sb.AppendLine($"FirewallLanAllowed: {fw.IsLanInboundAllowed} (TCP={fw.EffectiveTcpProfiles}, UDP={fw.EffectiveUdpProfiles})");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"FirewallInspectionError: {ex.Message}");
        }

        sb.AppendLine();
        sb.AppendLine("=== Discovered Speakers ===");
        foreach (var r in Renderers)
        {
            var miPlay = _miPlaySupportCache.TryGetValue(r.Device.Address, out var supported)
                ? supported.ToString()
                : "unknown";
            var role = r.IsLeftChannel ? "Left" : r.IsRightChannel ? "Right" : r.IsSelected ? "Selected" : "Idle";
            sb.AppendLine($"- {r.FriendlyName} ({r.Device.ModelName}) @ {r.Device.Address} | MiPlay={miPlay} | Role={role} | Vol={r.Volume}%");
        }
        if (Renderers.Count == 0) sb.AppendLine("(none)");

        sb.AppendLine();
        sb.AppendLine("=== Active Cast Speakers ===");
        foreach (var s in ActiveCastSpeakers)
        {
            var err = string.IsNullOrWhiteSpace(s.ErrorMessage) ? string.Empty : $" | Err={s.ErrorMessage}";
            sb.AppendLine($"- {s.FriendlyName} [{s.StateText}] {s.ProtocolSummaryText} | {s.MetricsText}{err}");
        }
        if (ActiveCastSpeakers.Count == 0) sb.AppendLine("(none)");

        sb.AppendLine();
        sb.AppendLine("=== Audio Environment ===");
        sb.Append(WindowsLocalOutputManager.DescribeAudioEnvironmentSnapshot(_settings.SilentOutputEndpointId));
        return sb.ToString();
    }

    public void ReportInitializationFailure(Exception exception)
    {
        StatusText = SystemLanguage.Select("初始化失败", "Initialization failed");
        ErrorText = exception.Message;
        _engine.Logger.Error(SystemLanguage.Select("应用初始化失败", "App initialization failed"), exception);
    }

    public async Task StopCastingAsync()
    {
        Interlocked.Increment(ref _stopGeneration);
        IsBusy = true;
        try
        {
            await _engine.StopAllAsync();
            StatusText = SystemLanguage.Select("投送已停止", "Casting stopped");
            _engine.Logger.Info(SystemLanguage.Select("投送已停止", "Casting stopped"));
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            _engine.Logger.Error(SystemLanguage.Select("停止投送失败", "Failed to stop casting"), ex);
        }
        finally
        {
            ClearRendererSelection();
            IsBusy = false;
            NotifyCastStateChanged();
        }
    }

    private void SetSpeakerOnlyPlayback(bool value)
    {
        if (!SetField(ref _isSpeakerOnlyPlayback, value, nameof(IsSpeakerOnlyPlayback))) return;
        _settings = _settings with { SpeakerOnlyPlayback = value };
        if (_isInitialized)
        {
            _engine.Logger.Info($"Speaker-only playback set to: {value} (casting={IsCasting})");
            _ = SaveSettingsAsync(_settings, "speaker-only");
        }
        UpdateProcessSpeakerOnlyDriverNotice();
    }

    private async Task SetSpeakerOnlyPlaybackWhileCastingAsync(bool value)
    {
        if (_engine.State.Protocol == CastProtocol.LocalSpeaker)
        {
            SetSpeakerOnlyPlayback(value);
            StatusText = SystemLanguage.Select(
                "已保存“仅音箱播放”设置（将在下次无线投送时生效）",
                "Saved \"Speakers only\" preference (applies to the next wireless cast)");
            NotifyCastStateChanged();
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            await _engine.SetSpeakerOnlyWhileCastingAsync(value, _lifetime.Token);
            SetSpeakerOnlyPlayback(value);
            StatusText = value
                ? SystemLanguage.Select("已开启仅音箱播放", "Speaker-only playback is on")
                : SystemLanguage.Select("已恢复电脑播放", "PC playback is restored");
        }
        catch (Exception exception)
        {
            OnPropertyChanged(nameof(IsSpeakerOnlyPlayback));
            ErrorText = exception.Message;
            _engine.Logger.Error(SystemLanguage.Select("切换仅音箱播放失败", "Failed to switch speaker-only playback"), exception);
        }
        finally
        {
            IsBusy = false;
            NotifyCastStateChanged();
        }
    }

    private void SetSelectedSource(AudioSourceItem? value) => SetField(ref _selectedSource, value, nameof(SelectedSource));

    private void SetProcessMode(bool value)
    {
        if (!SetProcessModeCore(value)) return;
        RefreshSources();
        UpdateProcessSpeakerOnlyDriverNotice();
        if (value && !_engine.IsVirtualSpeakerAvailable)
        {
            VirtualDriverInstallPromptRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void UpdateProcessSpeakerOnlyDriverNotice()
    {
        NotifyVirtualDriverStateChanged();
        if (IsCasting) return;
        var notice = WindowsLocalOutputManager.GetSingleAppDriverRequiredMessage();
        if (_isProcessMode && _isSpeakerOnlyPlayback && !_engine.IsVirtualSpeakerAvailable)
        {
            ErrorText = notice;
        }
        else if (string.Equals(ErrorText, notice, StringComparison.Ordinal))
        {
            ErrorText = string.Empty;
        }
    }

    private void NotifyVirtualDriverStateChanged()
    {
        OnPropertyChanged(nameof(IsVirtualSpeakerAvailable));
        OnPropertyChanged(nameof(VirtualDriverInstallBannerVisibility));
        OnPropertyChanged(nameof(SilentOutputStatusText));
        OnPropertyChanged(nameof(SilentOutputStatusVisibility));
    }

    public void OpenVbCableDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo(VbCableDownloadUrl)
            {
                UseShellExecute = true,
            });
            StatusText = SystemLanguage.Select("已打开 VB-Cable 下载页面", "Opened VB-Cable download page");
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            _engine.Logger.Error(SystemLanguage.Select("打开 VB-Cable 下载页面失败", "Failed to open VB-Cable download page"), ex);
        }
    }

    private void RefreshSilentOutputOptions()
    {
        IReadOnlyList<AudioSourceItem> outputs;
        try
        {
            outputs = _engine.GetAudioSources(processMode: false);
        }
        catch
        {
            outputs = [];
        }

        _suppressSilentOutputEvents = true;
        try
        {
            SilentOutputOptions.Clear();
            var autoOption = new AudioSourceItem(string.Empty, Text.SilentOutputAutoOption);
            SilentOutputOptions.Add(autoOption);
            foreach (var output in outputs)
            {
                SilentOutputOptions.Add(output);
            }

            var targetId = _settings.SilentOutputEndpointId;
            var match = !string.IsNullOrWhiteSpace(targetId)
                ? SilentOutputOptions.FirstOrDefault(o => string.Equals(o.Id, targetId, StringComparison.OrdinalIgnoreCase))
                : null;
            _selectedSilentOutputOption = match ?? autoOption;
            OnPropertyChanged(nameof(SelectedSilentOutputOption));
        }
        finally
        {
            _suppressSilentOutputEvents = false;
        }
        NotifyVirtualDriverStateChanged();
    }

    private bool SetProcessModeCore(bool value)
    {
        if (!SetField(ref _isProcessMode, value, nameof(IsProcessMode))) return false;
        OnPropertyChanged(nameof(IsSystemMode));
        OnPropertyChanged(nameof(AudioSourceSelectorVisibility));
        OnPropertyChanged(nameof(CanUseSpeakerOnlyPlayback));
        OnPropertyChanged(nameof(VirtualDriverInstallBannerVisibility));
        return true;
    }

    private void ReconcileCaptureModeSelection()
    {
        _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(IsProcessMode));
            OnPropertyChanged(nameof(IsSystemMode));
        });
    }

    private void BeginProcessModeSwitch(bool processMode)
    {
        if (IsCasting && _engine.State.Protocol == CastProtocol.LocalSpeaker)
        {
            ErrorText = SystemLanguage.Select(
                "本机零延迟直出仅支持系统全部声音；请先停止本机直出后再切换音频来源模式。",
                "0 ms PC direct pass-through only supports all system audio. Stop local pass-through before switching capture mode.");
            ReconcileCaptureModeSelection();
            return;
        }

        if (processMode && _isSpeakerOnlyPlayback && !_engine.IsVirtualSpeakerAvailable)
        {
            ErrorText = WindowsLocalOutputManager.GetSingleAppDriverRequiredMessage();
            ReconcileCaptureModeSelection();
            VirtualDriverInstallPromptRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        IReadOnlyList<AudioSourceItem> items;
        try
        {
            items = _engine.GetAudioSources(processMode);
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
            ReconcileCaptureModeSelection();
            return;
        }

        var source = processMode
            ? items.FirstOrDefault(item => item.Id == _settings.LastSourceId) ?? items.FirstOrDefault()
            : items.FirstOrDefault();
        if (source is null)
        {
            ErrorText = SystemLanguage.Select("当前模式没有可用的音频来源。", "The selected mode has no available audio source.");
            ReconcileCaptureModeSelection();
            return;
        }

        var snapshot = items.ToArray();
        _ = SwitchAudioSourceWhileCastingAsync(processMode, source, () =>
        {
            SetProcessModeCore(processMode);
            Sources.Clear();
            foreach (var item in snapshot) Sources.Add(item);
            SetSelectedSource(source);
        });
    }

    private async Task SwitchAudioSourceWhileCastingAsync(bool processMode, AudioSourceItem source, Action commitSelection)
    {
        if (_selectedSource is null) return;
        var previousSelection = CreateCaptureSelection(_isProcessMode, _selectedSource);
        var nextSelection = CreateCaptureSelection(processMode, source);
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            await _engine.SwitchAudioSourceWhileCastingAsync(
                previousSelection,
                nextSelection,
                _isSpeakerOnlyPlayback,
                _lifetime.Token);
            commitSelection();
            _settings = _settings with { CaptureMode = processMode ? "Process" : "SystemMix", LastSourceId = source.Id };
            _engine.Logger.Info($"Audio source switched while casting: mode={(processMode ? "Process" : "SystemMix")}, source={source.DisplayName}");
            StatusText = SystemLanguage.Select(
                $"音频来源已切换为 {source.DisplayName}，投送保持连接",
                $"Audio source changed to {source.DisplayName}; casting remains connected");
        }
        catch (Exception exception)
        {
            OnPropertyChanged(nameof(SelectedSource));
            OnPropertyChanged(nameof(IsProcessMode));
            OnPropertyChanged(nameof(IsSystemMode));
            ErrorText = exception.Message;
            _engine.Logger.Error(SystemLanguage.Select("投送中切换音频来源失败", "Failed to switch the audio source while casting"), exception);
        }
        finally
        {
            IsBusy = false;
            NotifyCastStateChanged();
        }
    }

    private static CaptureSelection CreateCaptureSelection(bool processMode, AudioSourceItem source) =>
        processMode
            ? new CaptureSelection.Process(
                source.ProcessId ?? throw new InvalidOperationException(SystemLanguage.Select("所选应用已经退出。", "The selected application has exited.")),
                source.DisplayName,
                true)
            : new CaptureSelection.SystemMix(source.Id, source.DisplayName);

    private void SetStereoSplitMode(bool value)
    {
        if (!SetField(ref _isStereoSplitMode, value, nameof(IsStereoSplitMode))) return;
        OnPropertyChanged(nameof(NormalRendererListVisibility));
        OnPropertyChanged(nameof(StereoRendererListsVisibility));
        _suppressSelectionEvents = true;
        try
        {
            foreach (var renderer in Renderers)
            {
                renderer.IsSelected = false;
                renderer.IsLeftChannel = false;
                renderer.IsRightChannel = false;
                renderer.IsStereoMode = value;
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
        Interlocked.Increment(ref _stereoSelectionRevision);
        NotifyRendererSelectionChanged();
    }

    private async Task StopCastingThenApplyAsync(Action apply)
    {
        try
        {
            await StopCastingAsync();
            if (!_lifetime.IsCancellationRequested) apply();
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
            _engine.Logger.Error(SystemLanguage.Select("停止投送并切换选择失败", "Failed to stop casting and change the selection"), exception);
        }
    }

    private void RefreshSources()
    {
        var isCasting = IsCasting;
        var previousSource = SelectedSource;
        var previousId = previousSource?.Id ?? _settings.LastSourceId;
        IReadOnlyList<AudioSourceItem> items;
        try
        {
            _engine.RefreshAudioSources(IsProcessMode);
            items = _engine.AudioSources;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            _engine.Logger.Error(SystemLanguage.Select("枚举音源失败", "Failed to enumerate audio sources"), ex);
            return;
        }

        Sources.Clear();
        foreach (var item in items) Sources.Add(item);
        if (isCasting && previousSource is not null && Sources.All(item => item.Id != previousSource.Id))
        {
            Sources.Insert(0, previousSource);
        }

        var refreshed = IsProcessMode
            ? Sources.FirstOrDefault(item => item.Id == previousId) ?? Sources.FirstOrDefault()
            : Sources.FirstOrDefault();
        if (isCasting) SetSelectedSource(refreshed ?? previousSource);
        else SelectedSource = refreshed;
        RefreshSilentOutputOptions();
    }

    private async Task RefreshRenderersAsync()
    {
        if (!await _discoveryGate.WaitAsync(0, _lifetime.Token)) return;
        _miPlaySupportCache.Clear();
        var updateDiscoveryStatus = !IsCasting;
        IsBusy = true;
        if (updateDiscoveryStatus)
        {
            ErrorText = string.Empty;
            StatusText = SystemLanguage.Select("正在搜索局域网音箱…", "Searching for speakers on the local network…");
        }
        try
        {
            var leftUdns = Renderers.Where(r => r.IsLeftChannel).Select(r => r.Udn).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rightUdns = Renderers.Where(r => r.IsRightChannel).Select(r => r.Udn).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stopGen = Volatile.Read(ref _stopGeneration);
            var devices = await _engine.DiscoverRenderersAsync(_lifetime.Token);
            RendererItemViewModel[] items = [];
            await RunOnUiAsync(() =>
            {
                var stoppedDuringDiscovery = stopGen != Volatile.Read(ref _stopGeneration);
                var replacement = new List<RendererItemViewModel>(devices.Count);
                foreach (var device in devices)
                {
                    var item = new RendererItemViewModel(device, _rendererVolumeAdapter, _engine.Logger, _lifetime.Token)
                    {
                        IsSelected = !IsStereoSplitMode && !stoppedDuringDiscovery && _engine.HasActiveSession(device.Udn),
                        IsLeftChannel = IsStereoSplitMode && !stoppedDuringDiscovery && leftUdns.Contains(device.Udn),
                        IsRightChannel = IsStereoSplitMode && !stoppedDuringDiscovery && rightUdns.Contains(device.Udn),
                        IsStereoMode = IsStereoSplitMode,
                        IsSelectionEnabled = !IsBusy,
                    };
                    item.SelectionChanged += OnRendererSelectionChanged;
                    item.ChannelAssignmentChanged += OnRendererChannelAssignmentChanged;
                    item.VolumeChanged += OnRendererVolumeChanged;
                    replacement.Add(item);
                }

                foreach (var renderer in Renderers)
                {
                    renderer.SelectionChanged -= OnRendererSelectionChanged;
                    renderer.ChannelAssignmentChanged -= OnRendererChannelAssignmentChanged;
                    renderer.VolumeChanged -= OnRendererVolumeChanged;
                    renderer.Dispose();
                }
                _renderers.ReplaceAll(replacement);
                items = [.. replacement];
                NotifyRendererSelectionChanged();
                NotifyCastStateChanged();
                if (!IsCasting)
                {
                    StatusText = Renderers.Count == 0
                        ? SystemLanguage.Select("未找到 DLNA MediaRenderer", "No DLNA MediaRenderer found")
                        : SystemLanguage.Select($"已发现 {Renderers.Count} 台音箱", Renderers.Count == 1 ? "Found 1 speaker" : $"Found {Renderers.Count} speakers");
                }
            });
            await LoadRendererVolumesAsync(items);
            if (updateDiscoveryStatus && string.IsNullOrWhiteSpace(ErrorText))
            {
                await RunOnUiAsync(UpdateProcessSpeakerOnlyDriverNotice);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (updateDiscoveryStatus)
            {
                ErrorText = ex.Message;
                StatusText = SystemLanguage.Select("音箱发现失败", "Speaker discovery failed");
            }
            _engine.Logger.Error(SystemLanguage.Select("SSDP 搜索失败", "SSDP search failed"), ex);
        }
        finally
        {
            IsBusy = false;
            _discoveryGate.Release();
        }
    }

    private async Task LoadRendererVolumesAsync(IEnumerable<RendererItemViewModel> renderers)
    {
        var results = await Task.WhenAll(renderers.Select(async renderer =>
        {
            if (!renderer.CanControlVolume) return (Renderer: renderer, Volume: (int?)null);
            try
            {
                return (Renderer: renderer, Volume: await _engine.GetRendererVolumeAsync(renderer.Device, _lifetime.Token));
            }
            catch (Exception exception)
            {
                _engine.Logger.Error(SystemLanguage.Select($"读取 {renderer.FriendlyName} 音量失败", $"Failed to read the volume for {renderer.FriendlyName}"), exception);
                return (Renderer: renderer, Volume: (int?)null);
            }
        }));
        await RunOnUiAsync(() =>
        {
            foreach (var (renderer, volume) in results) renderer.SetInitialVolume(volume);
            UpdateStereoMasterVolumeFromSelection();
        });
    }

    private async Task ApplyRendererSelectionAsync(RendererItemViewModel renderer)
    {
        try { await _selectionGate.WaitAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }

        try
        {
            if (renderer.IsSelected) await StartRendererAsync(renderer);
            else await StopRendererAsync(renderer);
        }
        finally
        {
            _selectionGate.Release();
        }
    }

    private async Task ApplyStereoGroupAsync(int revision)
    {
        try { await _selectionGate.WaitAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }

        try
        {
            if (revision != Volatile.Read(ref _stereoSelectionRevision) || !IsStereoSplitMode) return;
            var stopGen = Volatile.Read(ref _stopGeneration);
            var invalidLocalStereo = Renderers
                .Where(r => IsLocalSpeaker(r.Device) && (r.IsLeftChannel || r.IsRightChannel))
                .ToArray();
            if (invalidLocalStereo.Length > 0)
            {
                foreach (var localVm in invalidLocalStereo)
                {
                    ClearRendererAssignment(localVm);
                }
                ErrorText = SystemLanguage.Select(
                    "立体声拆分模式暂不支持混入本机扬声器。",
                    "Stereo split mode does not support local PC speakers.");
                return;
            }

            var leftRenderers = Renderers.Where(r => r.IsLeftChannel).ToArray();
            var rightRenderers = Renderers.Where(r => r.IsRightChannel).ToArray();
            if (leftRenderers.Length == 0 || rightRenderers.Length == 0)
            {
                StatusText = SystemLanguage.Select("左、右声道都需要选择至少一台音箱", "Select at least one speaker for both the left and right channels");
                return;
            }

            var targets = leftRenderers.Select(r => new CastTargetRequest(r.Device, AudioChannelRoute.LeftAsMono))
                .Concat(rightRenderers.Select(r => new CastTargetRequest(r.Device, AudioChannelRoute.RightAsMono)))
                .ToArray();
            if (targets.Length > 63)
            {
                ErrorText = SystemLanguage.Select("左右声道合计最多支持 63 台音箱。", "The left and right channel groups support up to 63 speakers in total.");
                return;
            }

            RefreshNetworkStatus();
            if (!IsPrivateNetwork)
            {
                ErrorText = SystemLanguage.Select("请先把家庭 Wi-Fi 设为“专用网络”，再开始投送。", "Set your home Wi-Fi to a Private network before casting.");
                return;
            }
            if (SelectedSource is null)
            {
                ErrorText = SystemLanguage.Select("当前没有可用的音频来源。", "No audio source is currently available.");
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;
            StatusText = SystemLanguage.Select(
                $"正在启动左声道 {leftRenderers.Length} 台、右声道 {rightRenderers.Length} 台音箱…",
                $"Starting {leftRenderers.Length} left-channel and {rightRenderers.Length} right-channel speakers…");
            if (!IsProcessMode)
            {
                var liveDefault = _engine.GetAudioSources(processMode: false).FirstOrDefault();
                if (liveDefault is not null) SetSelectedSource(liveDefault);
            }
            var selection = CreateCaptureSelection(IsProcessMode, SelectedSource);
            var miPlayFlags = await Task.WhenAll(targets.Select(t => ProbeMiPlaySupportAsync(t.Renderer, _lifetime.Token)));
            if (revision != Volatile.Read(ref _stereoSelectionRevision) ||
                stopGen != Volatile.Read(ref _stopGeneration) ||
                !IsStereoSplitMode)
            {
                return;
            }
            var useMiPlayGroup = miPlayFlags.Length > 0 && miPlayFlags.All(supported => supported);
            var offset = TimeSpan.FromMilliseconds(_miPlayTimeOffsetMilliseconds);
            CastTargetResult[] results;
            var updatedRunningMiPlayGroup = false;
            if (useMiPlayGroup && _engine.HasActiveSharedMiPlaySession && _engine.GetActiveSessionCount() > 0)
            {
                updatedRunningMiPlayGroup = true;
                results = await _engine.UpdateMiPlayGroupAsync(targets, selection, IsSpeakerOnlyPlayback, offset, _lifetime.Token);
            }
            else if (useMiPlayGroup)
            {
                if (_engine.GetActiveSessionCount() > 0) await _engine.StopAllAsync();
                if (revision != Volatile.Read(ref _stereoSelectionRevision) ||
                    stopGen != Volatile.Read(ref _stopGeneration) ||
                    !IsStereoSplitMode)
                {
                    return;
                }
                results = await _engine.StartMiPlayGroupAsync(
                    targets,
                    selection,
                    IsSpeakerOnlyPlayback,
                    offset,
                    MiPlayAudioCodecPreference.AutoPreferLowLatency,
                    _lifetime.Token);
            }
            else
            {
                if (_engine.GetActiveSessionCount() > 0) await _engine.StopAllAsync();
                if (revision != Volatile.Read(ref _stereoSelectionRevision) ||
                    stopGen != Volatile.Read(ref _stopGeneration) ||
                    !IsStereoSplitMode)
                {
                    return;
                }
                results = await _engine.StartDlnaTargetsAsync(targets, selection, _settings.AllowMp3Fallback, IsSpeakerOnlyPlayback, _lifetime.Token);
            }

            if (stopGen != Volatile.Read(ref _stopGeneration))
            {
                return;
            }

            var failures = results.Where(r => r.Error is not null).ToArray();
            if (failures.Length > 0)
            {
                if (!updatedRunningMiPlayGroup) await _engine.StopAllAsync();
                throw new AggregateException(failures.Select(r => r.Error!));
            }

            _settings = _settings with
            {
                LastRendererUdn = targets[0].Renderer.Udn,
                CaptureMode = IsProcessMode ? "Process" : "SystemMix",
                LastSourceId = SelectedSource.Id,
                TransportMode = useMiPlayGroup ? "MiPlay" : "DLNA"
            };
            await _engine.SettingsStore.SaveAsync(_settings, _lifetime.Token);
            StatusText = SystemLanguage.Select(
                $"立体声播放：左 {leftRenderers.Length} 台 · 右 {rightRenderers.Length} 台",
                $"Stereo playback: left {leftRenderers.Length} · right {rightRenderers.Length}");
            _engine.Logger.Info($"Stereo group started: left={leftRenderers.Length}, right={rightRenderers.Length}, source={SelectedSource.DisplayName}, timeOffsetMs={_miPlayTimeOffsetMilliseconds}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ErrorText = exception is AggregateException aggregate
                ? string.Join(Environment.NewLine, aggregate.InnerExceptions.Select(e => e.Message))
                : exception.Message;
            StatusText = SystemLanguage.Select("立体声播放启动失败", "Failed to start stereo playback");
            _engine.Logger.Error(SystemLanguage.Select("立体声播放启动失败", "Failed to start stereo playback"), exception);
        }
        finally
        {
            IsBusy = false;
            NotifyCastStateChanged();
            _selectionGate.Release();
        }
    }

    private async Task StartRendererAsync(RendererItemViewModel renderer)
    {
        if (_engine.HasActiveSession(renderer.Udn)) return;
        var isLocal = IsLocalSpeaker(renderer.Device);
        RefreshNetworkStatus();
        if (!isLocal && !IsPrivateNetwork)
        {
            ErrorText = SystemLanguage.Select("请先把家庭 Wi-Fi 设为“专用网络”，再开始投送。", "Set your home Wi-Fi to a Private network before casting.");
            SetRendererSelected(renderer, false);
            return;
        }
        if (SelectedSource is null)
        {
            ErrorText = SystemLanguage.Select("当前没有可用的音频来源。", "No audio source is currently available.");
            SetRendererSelected(renderer, false);
            return;
        }

        var stopGen = Volatile.Read(ref _stopGeneration);
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            if (!IsProcessMode)
            {
                var liveDefault = _engine.GetAudioSources(processMode: false).FirstOrDefault();
                if (liveDefault is not null) SetSelectedSource(liveDefault);
            }
            var selection = CreateCaptureSelection(IsProcessMode, SelectedSource);
            var useMiPlay = !isLocal && await ProbeMiPlaySupportAsync(renderer.Device, _lifetime.Token);
            if (stopGen != Volatile.Read(ref _stopGeneration) || !renderer.IsSelected)
            {
                return;
            }
            var protocol = isLocal
                ? CastProtocol.LocalSpeaker
                : (useMiPlay ? CastProtocol.MiPlay : CastProtocol.Dlna);
            var result = await _engine.StartSingleTargetAsync(
                protocol,
                new CastTargetRequest(renderer.Device),
                selection,
                _settings.AllowMp3Fallback,
                IsSpeakerOnlyPlayback,
                TimeSpan.FromMilliseconds(_miPlayTimeOffsetMilliseconds),
                MiPlayAudioCodecPreference.AutoPreferLowLatency,
                _lifetime.Token);
            if (result.Error is not null) throw result.Error;
            if (stopGen != Volatile.Read(ref _stopGeneration) || !_engine.HasActiveSession(renderer.Udn))
            {
                return;
            }

            if (!isLocal)
            {
                foreach (var localVm in Renderers.Where(r => IsLocalSpeaker(r.Device) && r.IsSelected).ToArray())
                {
                    SetRendererSelected(localVm, false);
                }

                _settings = _settings with
                {
                    LastRendererUdn = renderer.Udn,
                    CaptureMode = IsProcessMode ? "Process" : "SystemMix",
                    LastSourceId = SelectedSource.Id,
                    TransportMode = useMiPlay ? "MiPlay" : "DLNA"
                };
                try
                {
                    await _engine.SettingsStore.SaveAsync(_settings, _lifetime.Token);
                }
                catch (Exception saveEx)
                {
                    _engine.Logger.Error("Failed to persist last cast settings after successful start", saveEx);
                }
            }
            var count = _engine.GetActiveSessionCount();
            StatusText = count == 1
                ? GetSingleRendererStatusText(renderer)
                : SystemLanguage.Select($"正在向 {count} 台音箱投送", $"Casting to {count} speakers");
            _engine.Logger.Info(SystemLanguage.Select(
                $"开始投送到 {renderer.FriendlyName}，音源 {SelectedSource.DisplayName}",
                $"Started casting {SelectedSource.DisplayName} to {renderer.FriendlyName}"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            SetRendererSelected(renderer, false);
            _engine.Logger.Error(SystemLanguage.Select($"投送到 {renderer.FriendlyName} 启动失败", $"Failed to start casting to {renderer.FriendlyName}"), ex);
        }
        finally
        {
            IsBusy = false;
            NotifyCastStateChanged();
        }
    }

    private async Task StopRendererAsync(RendererItemViewModel renderer)
    {
        IsBusy = true;
        try
        {
            await _engine.StopTargetAsync(renderer.Udn);
            ErrorText = string.Empty;
            var count = _engine.GetActiveSessionCount();
            StatusText = count == 0
                ? SystemLanguage.Select("投送已停止", "Casting stopped")
                : count == 1
                    ? GetSingleRendererStatusText()
                    : SystemLanguage.Select($"正在向 {count} 台音箱投送", $"Casting to {count} speakers");
            _engine.Logger.Info(SystemLanguage.Select($"已停止向 {renderer.FriendlyName} 投送", $"Stopped casting to {renderer.FriendlyName}"));
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            _engine.Logger.Error(SystemLanguage.Select($"停止向 {renderer.FriendlyName} 投送失败", $"Failed to stop casting to {renderer.FriendlyName}"), ex);
        }
        finally
        {
            IsBusy = false;
            NotifyCastStateChanged();
        }
    }

    private static bool IsLocalSpeaker(RendererDevice device) =>
        device.Udn.StartsWith("local:", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> ProbeMiPlaySupportAsync(RendererDevice device, CancellationToken cancellationToken)
    {
        if (IsLocalSpeaker(device))
        {
            return false;
        }

        if (device.Udn.StartsWith("miplay:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var address = device.Address;
        if (_miPlaySupportCache.TryGetValue(address, out var cached))
        {
            return cached;
        }

        if (MiPlayRustCore.IsControlEndpointSessionOwned(address))
        {
            return true;
        }
        var supported = false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(350);
            using var client = new TcpClient();
            await client.ConnectAsync(address, MiPlayProtocolConstants.DefaultControlPort, timeoutCts.Token).ConfigureAwait(false);
            supported = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            supported = false;
        }
        catch (SocketException)
        {
            supported = false;
        }
        _miPlaySupportCache[address] = supported;
        return supported;
    }

    private bool CanToggleMiPlayPlayback() =>
        !IsBusy && !IsMiPlayPlaybackControlBusy && _engine.CanToggleMiPlayPlayback();

    private async Task ToggleMiPlayPlaybackAsync()
    {
        IsMiPlayPlaybackControlBusy = true;
        ErrorText = string.Empty;
        try
        {
            var resumed = await _engine.ToggleMiPlayPlaybackAsync(_lifetime.Token);
            _engine.Logger.Info($"MiPlay playback toggled: {(resumed ? "resumed" : "paused")}");
            await RunOnUiAsync(() =>
            {
                SpeakerPlaybackStatusText = GetSpeakerPlaybackStatusText();
                SyncActiveCastSpeakers();
                StatusText = resumed
                    ? SystemLanguage.Select("音箱已继续播放", "Speaker playback resumed")
                    : SystemLanguage.Select("音箱已暂停", "Speaker playback paused");
                RaiseMiPlayPlaybackControlStateChanged();
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await RunOnUiAsync(() =>
            {
                ErrorText = exception.Message;
                _engine.Logger.Error(SystemLanguage.Select("手动发送 MiPlay 播放控制序列失败", "Failed to send the MiPlay playback-control sequence"), exception);
            });
        }
        finally
        {
            await RunOnUiAsync(() => IsMiPlayPlaybackControlBusy = false);
        }
    }

    private void OnEngineDlnaDiagnosticsChanged(object? sender, DlnaDiagnosticsEventArgs e)
    {
        var diagnostics = e.Diagnostics;
        _ = RunOnUiAsync(() =>
        {
            var singleProfile = diagnostics.Profile switch
            {
                StreamProfile.PcmWave => "PCM / WAV",
                StreamProfile.Mp3Cbr320 => "MP3 320 kbps",
                _ => SystemLanguage.Select("未连接", "Not connected")
            };
            var singleDiagnostics = SystemLanguage.Select(
                $"应用缓冲 {diagnostics.BufferedMilliseconds} 毫秒（目标 60 毫秒） · 溢出 {diagnostics.Overruns} · 欠载 {diagnostics.Underruns}",
                $"App buffer {diagnostics.BufferedMilliseconds} ms (60 ms target) · Overruns {diagnostics.Overruns} · Underruns {diagnostics.Underruns}");
            UpdateSessionDiagnostics(e.Renderer, diagnostics.Message, singleProfile, singleDiagnostics, diagnostics.LastError);
            if (diagnostics.State == CastSessionState.Streaming && DateTimeOffset.UtcNow >= _nextDiagnosticsLogAt)
            {
                _engine.Logger.Info($"投送诊断：profile={ProfileText}, buffer={diagnostics.BufferedMilliseconds}ms, overruns={diagnostics.Overruns}, underruns={diagnostics.Underruns}");
                _nextDiagnosticsLogAt = DateTimeOffset.UtcNow.AddSeconds(5);
            }
            NotifyCastStateChanged();
        });
    }

    private void OnEngineMiPlayDiagnosticsChanged(object? sender, MiPlayDiagnosticsEventArgs e)
    {
        var diagnostics = e.Diagnostics;
        _ = RunOnUiAsync(() =>
        {
            SpeakerPlaybackStatusText = GetSpeakerPlaybackStatusText();
            RaiseMiPlayPlaybackControlStateChanged();
            var singleProfile = FormatMiPlayProfileText(diagnostics);
            var singleDiagnostics = FormatMiPlayDiagnosticsText(diagnostics);
            UpdateSessionDiagnostics(e.Renderer, diagnostics.Message, singleProfile, singleDiagnostics, diagnostics.LastError);
            if (!string.IsNullOrWhiteSpace(diagnostics.ProtocolEvidence))
            {
                _engine.Logger.Info($"MiPlay wire evidence: {diagnostics.ProtocolEvidence}");
            }
            if (diagnostics.State == MiPlayCastState.Streaming)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                if (!_nextMiPlayDiagnosticsLogAtByUdn.TryGetValue(e.Renderer.Udn, out var nextLogAt) || nowUtc >= nextLogAt)
                {
                    _engine.Logger.Info(
                        $"MiPlay streaming diagnostics: renderer={e.Renderer.FriendlyName}, " +
                        $"buffer={diagnostics.BufferedMilliseconds}ms, overruns={diagnostics.Overruns}, underruns={diagnostics.Underruns}, " +
                        $"accessUnits={diagnostics.AccessUnits}, rtpFrames={diagnostics.RtpFrames}, " +
                        $"sendGapMin={diagnostics.MinimumMediaSendGapMilliseconds:F3}ms, sendGapMax={diagnostics.MaximumMediaSendGapMilliseconds:F3}ms, " +
                        $"pushMax={diagnostics.MaximumMediaPushDurationMilliseconds:F3}ms, " +
                        $"encodedAgeMin={diagnostics.MinimumEncodedAccessUnitAgeMilliseconds:F3}ms, encodedAgeMax={diagnostics.MaximumEncodedAccessUnitAgeMilliseconds:F3}ms, " +
                        $"receiverLatencyMs={diagnostics.ReceiverReportedLatencyMilliseconds?.ToString() ?? "unknown"}, " +
                        $"bitrate={diagnostics.ReceiverReportedBitrate?.ToString() ?? "unknown"}, " +
                        $"encrypted={diagnostics.MediaEncrypted?.ToString() ?? "unknown"}");
                    _nextMiPlayDiagnosticsLogAtByUdn[e.Renderer.Udn] = nowUtc.AddSeconds(5);
                }
            }
            if (diagnostics.State == MiPlayCastState.Error)
            {
                _engine.Logger.Error(SystemLanguage.Select(
                    $"MiPlay 会话失败：{diagnostics.LastError ?? diagnostics.Message}",
                    $"MiPlay session failed: {diagnostics.LastError ?? diagnostics.Message}"));
                var vm = Renderers.FirstOrDefault(r => string.Equals(r.Udn, e.Renderer.Udn, StringComparison.OrdinalIgnoreCase));
                if (diagnostics.FailureKind == MiPlayCastFailureKind.ReceiverBusy)
                {
                    if (vm is not null) ClearRendererAssignment(vm);
                    _ = _engine.StopTargetAsync(e.Renderer.Udn);
                    StatusText = SystemLanguage.Select($"{e.Renderer.FriendlyName} 被其他设备占用", $"{e.Renderer.FriendlyName} is in use by another device");
                    ErrorText = SystemLanguage.Select("音箱被其他设备占用", "The speaker is in use by another device.");
                }
                else if (diagnostics.FailureKind == MiPlayCastFailureKind.TransportStall)
                {
                    _ = _engine.RecoverStalledMiPlayMemberAsync(e.Renderer, IsRendererAssignedToRoute, _lifetime.Token);
                }
                else if (vm is not null)
                {
                    ClearRendererAssignment(vm);
                }
            }
            NotifyCastStateChanged();
        });
    }

    private void OnEngineMiPlayMemberRecovered(object? sender, MiPlayMemberEventArgs e) =>
        _ = RunOnUiAsync(() =>
        {
            StatusText = e.Message;
            _engine.Logger.Info(e.Message);
            NotifyCastStateChanged();
        });

    private void OnEngineMiPlayMemberFailed(object? sender, MiPlayMemberEventArgs e) =>
        _ = RunOnUiAsync(() =>
        {
            StatusText = e.Message;
            if (e.Error is not null) ErrorText = e.Error.Message;
            _engine.Logger.Info(e.Message);
            NotifyCastStateChanged();
        });

    private bool IsRendererAssignedToRoute(RendererDevice device, AudioChannelRoute route)
    {
        var vm = Renderers.FirstOrDefault(r => string.Equals(r.Udn, device.Udn, StringComparison.OrdinalIgnoreCase));
        if (vm is null) return false;
        return route switch
        {
            AudioChannelRoute.LeftAsMono => vm.IsLeftChannel,
            AudioChannelRoute.RightAsMono => vm.IsRightChannel,
            _ => vm.IsSelected,
        };
    }

    private void UpdateSessionDiagnostics(
        RendererDevice renderer,
        string fallbackStatus,
        string singleProfile,
        string singleDiagnostics,
        string? lastError)
    {
        var (dlna, miPlay) = _engine.GetActiveDiagnostics();
        var count = dlna.Length + miPlay.Length;
        StatusText = count switch
        {
            > 1 => GetMultiRendererStatusText(count),
            1 => GetSingleRendererStatusText(Renderers.FirstOrDefault(r => string.Equals(r.Udn, renderer.Udn, StringComparison.OrdinalIgnoreCase))),
            _ => fallbackStatus
        };
        ProfileText = count > 1 ? GetAggregateProfileText(dlna, miPlay) : singleProfile;
        DiagnosticsText = count > 1 ? GetAggregateDiagnosticsText(dlna, miPlay) : singleDiagnostics;
        SyncActiveCastSpeakers();
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            ErrorText = lastError.Contains(renderer.FriendlyName, StringComparison.OrdinalIgnoreCase)
                ? lastError
                : SystemLanguage.Select($"{renderer.FriendlyName}：{lastError}", $"{renderer.FriendlyName}: {lastError}");
        }
        else if (count > 0 &&
                 dlna.All(d => d.State == CastSessionState.Streaming && string.IsNullOrWhiteSpace(d.LastError)) &&
                 miPlay.All(m => m.State == MiPlayCastState.Streaming && string.IsNullOrWhiteSpace(m.LastError)))
        {
            ErrorText = string.Empty;
        }
    }

    private void SyncActiveCastSpeakers()
    {
        var snapshots = _engine.GetActiveSpeakerStatuses();
        var activeUdns = new HashSet<string>(snapshots.Select(s => s.Udn), StringComparer.OrdinalIgnoreCase);

        for (var i = ActiveCastSpeakers.Count - 1; i >= 0; i--)
        {
            if (!activeUdns.Contains(ActiveCastSpeakers[i].Udn))
            {
                ActiveCastSpeakers.RemoveAt(i);
            }
        }

        for (var i = 0; i < snapshots.Count; i++)
        {
            var snap = snapshots[i];
            var existingIndex = -1;
            for (var j = 0; j < ActiveCastSpeakers.Count; j++)
            {
                if (string.Equals(ActiveCastSpeakers[j].Udn, snap.Udn, StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                ActiveCastSpeakers[existingIndex].Update(snap);
                if (existingIndex != i)
                {
                    ActiveCastSpeakers.Move(existingIndex, i);
                }
            }
            else
            {
                ActiveCastSpeakers.Insert(i, new ActiveCastSpeakerItemViewModel(snap));
            }
        }

        OnPropertyChanged(nameof(ActiveCastSpeakersVisibility));
        UpdateCastSummaryMetrics(snapshots);
        if (snapshots.Count > 0 && snapshots.All(s => s.Protocol == CastProtocol.LocalSpeaker))
        {
            ProfileText = SystemLanguage.Select("本机原生直出", "Native direct");
        }
    }

    private void UpdateCastSummaryMetrics(IReadOnlyList<ActiveCastSpeakerStatus> snapshots)
    {
        if (snapshots.Count == 0)
        {
            CastSummarySubtitleText = string.Empty;
            SummarySpeakersValue = "0";
            SummaryBufferValue = "--";
            SummaryLatencyValue = "--";
            SummaryDropsValue = "0 / 0";
            return;
        }

        var sourceName = _isProcessMode
            ? (_selectedSource?.DisplayName ?? SystemLanguage.Select("应用音频", "App audio"))
            : SystemLanguage.Select("系统全部声音", "All system audio");
        var outputMode = snapshots.All(s => s.Protocol == CastProtocol.LocalSpeaker)
            ? SystemLanguage.Select("本机原生直出", "Native PC direct")
            : (_isSpeakerOnlyPlayback
                ? SystemLanguage.Select("仅音箱播放", "Speakers only")
                : SystemLanguage.Select("电脑同步发声", "PC audio on"));
        CastSummarySubtitleText = SystemLanguage.Select(
            $"来源：{sourceName} · {outputMode}",
            $"Source: {sourceName} · {outputMode}");

        var leftCount = snapshots.Count(s => s.ChannelRoute == AudioChannelRoute.LeftAsMono);
        var rightCount = snapshots.Count(s => s.ChannelRoute == AudioChannelRoute.RightAsMono);
        if (leftCount > 0 || rightCount > 0)
        {
            SummarySpeakersValue = SystemLanguage.Select($"左 {leftCount} · 右 {rightCount}", $"L {leftCount} · R {rightCount}");
        }
        else
        {
            var streamingCount = snapshots.Count(s => s.DisplayState == CastSpeakerDisplayState.Streaming);
            SummarySpeakersValue = streamingCount == snapshots.Count
                ? SystemLanguage.Select($"{snapshots.Count} 台", $"{snapshots.Count}")
                : $"{streamingCount}/{snapshots.Count}";
        }

        var maxBuf = snapshots.Max(s => s.BufferedMilliseconds);
        SummaryBufferValue = snapshots.Count > 1
            ? SystemLanguage.Select($"最大 {maxBuf} ms", $"Max {maxBuf} ms")
            : $"{maxBuf} ms";

        var latencies = snapshots
            .Where(s => s.ReceiverLatencyMilliseconds.HasValue)
            .Select(s => s.ReceiverLatencyMilliseconds!.Value)
            .ToArray();
        SummaryLatencyValue = latencies.Length switch
        {
            0 => "--",
            1 => $"{latencies[0]} ms",
            _ => $"{latencies.Min()}–{latencies.Max()} ms",
        };

        var totalOver = snapshots.Sum(s => s.Overruns);
        var totalUnder = snapshots.Sum(s => s.Underruns);
        SummaryDropsValue = $"{totalOver} / {totalUnder}";
    }

    private string GetMultiRendererStatusText(int activeSessionCount)
    {
        if (IsStereoSplitMode)
        {
            var leftCount = Renderers.Count(r => r.IsLeftChannel && _engine.HasActiveSession(r.Udn));
            var rightCount = Renderers.Count(r => r.IsRightChannel && _engine.HasActiveSession(r.Udn));
            return SystemLanguage.Select($"立体声播放：左 {leftCount} 台 · 右 {rightCount} 台", $"Stereo playback: left {leftCount} · right {rightCount}");
        }
        return SystemLanguage.Select($"正在向 {activeSessionCount} 台音箱投送", $"Casting to {activeSessionCount} speakers");
    }

    private string GetSingleRendererStatusText(RendererItemViewModel? preferredRenderer = null)
    {
        if (preferredRenderer is not null && _engine.HasActiveSession(preferredRenderer.Udn)) return preferredRenderer.FriendlyName;
        return Renderers.FirstOrDefault(r => _engine.HasActiveSession(r.Udn))?.FriendlyName
            ?? preferredRenderer?.FriendlyName
            ?? SystemLanguage.Select("正在投送", "Casting");
    }

    private static string FormatMiPlayProfileText(MiPlayCastDiagnostics diagnostics)
    {
        if (diagnostics.State == MiPlayCastState.Idle)
        {
            return SystemLanguage.Select("未连接", "Not connected");
        }
        if (string.IsNullOrWhiteSpace(diagnostics.NegotiatedCodecLabel))
        {
            return "MiPlay AAC";
        }
        var proto = diagnostics.NegotiatedUseV2.HasValue
            ? (diagnostics.NegotiatedUseV2.Value ? " · V2" : " · V1")
            : string.Empty;
        var enc = diagnostics.MediaEncrypted == true ? " AES" : string.Empty;
        return $"MiPlay {diagnostics.NegotiatedCodecLabel}{proto}{enc}";
    }

    private static string FormatMiPlayDiagnosticsText(MiPlayCastDiagnostics diagnostics)
    {
        var latencyPart = diagnostics.ReceiverReportedLatencyMilliseconds is int lat
            ? SystemLanguage.Select($" · 延迟 {lat} ms", $" · Latency {lat} ms")
            : string.Empty;
        var bitratePart = diagnostics.ReceiverReportedBitrate is int bps && bps > 0
            ? $" · {bps / 1000} kbps"
            : string.Empty;
        return SystemLanguage.Select(
            $"缓冲 {diagnostics.BufferedMilliseconds} ms{latencyPart}{bitratePart} · 音频单元 {diagnostics.AccessUnits} · RTP {diagnostics.RtpFrames} · 溢出 {diagnostics.Overruns} · 欠载 {diagnostics.Underruns}",
            $"Buffer {diagnostics.BufferedMilliseconds} ms{latencyPart}{bitratePart} · AU {diagnostics.AccessUnits} · RTP {diagnostics.RtpFrames} · Overruns {diagnostics.Overruns} · Underruns {diagnostics.Underruns}");
    }

    private static string GetAggregateProfileText(IReadOnlyList<CastDiagnostics> dlna, IReadOnlyList<MiPlayCastDiagnostics> miPlay)
    {
        if (miPlay.Count > 0 && dlna.Count == 0)
        {
            var miPlayProfiles = miPlay.Select(FormatMiPlayProfileText).Distinct().ToArray();
            return miPlayProfiles.Length == 1 ? miPlayProfiles[0] : "MiPlay";
        }
        if (dlna.Count > 0 && miPlay.Count > 0) return SystemLanguage.Select("多协议", "Multiple protocols");
        var profiles = dlna.Select(d => d.Profile).Distinct().ToArray();
        if (profiles.Length != 1) return SystemLanguage.Select("多种格式", "Multiple formats");
        return profiles[0] switch
        {
            StreamProfile.PcmWave => "PCM / WAV",
            StreamProfile.Mp3Cbr320 => "MP3 320 kbps",
            _ => SystemLanguage.Select("正在连接", "Connecting")
        };
    }

    private static string GetAggregateDiagnosticsText(IReadOnlyList<CastDiagnostics> dlna, IReadOnlyList<MiPlayCastDiagnostics> miPlay)
    {
        var count = dlna.Count + miPlay.Count;
        var maxBuf = dlna.Select(d => d.BufferedMilliseconds).Concat(miPlay.Select(d => d.BufferedMilliseconds)).DefaultIfEmpty().Max();
        var maxLatency = miPlay
            .Where(d => d.ReceiverReportedLatencyMilliseconds.HasValue)
            .Select(d => d.ReceiverReportedLatencyMilliseconds!.Value)
            .DefaultIfEmpty(-1)
            .Max();
        var latencyPart = maxLatency >= 0
            ? SystemLanguage.Select($" · 最大延迟 {maxLatency} ms", $" · Max latency {maxLatency} ms")
            : string.Empty;
        var overruns = dlna.Sum(d => d.Overruns) + miPlay.Sum(d => d.Overruns);
        var underruns = dlna.Sum(d => d.Underruns) + miPlay.Sum(d => d.Underruns);
        return SystemLanguage.Select(
            $"{count} 个会话 · 最大缓冲 {maxBuf} ms{latencyPart} · 溢出 {overruns} · 欠载 {underruns}",
            $"{count} sessions · Max buffer {maxBuf} ms{latencyPart} · Overruns {overruns} · Underruns {underruns}");
    }

    private string GetSpeakerPlaybackStatusText()
    {
        var statuses = _engine.GetMiPlayMemberStatuses()
            .Select(m =>
            {
                var state = m.Diagnostics.State switch
                {
                    MiPlayCastState.Streaming when m.IsReceiverPaused => SystemLanguage.Select("已暂停", "Paused"),
                    MiPlayCastState.Streaming => SystemLanguage.Select("播放中", "Playing"),
                    MiPlayCastState.AwaitingReceiver => SystemLanguage.Select("等待音箱", "Waiting for speaker"),
                    MiPlayCastState.Connecting or MiPlayCastState.Bootstrapping => SystemLanguage.Select("连接中", "Connecting"),
                    MiPlayCastState.Stopping => SystemLanguage.Select("停止中", "Stopping"),
                    MiPlayCastState.Error => SystemLanguage.Select("错误", "Error"),
                    _ => SystemLanguage.Select("准备中", "Preparing"),
                };
                return $"{m.Device.FriendlyName} {state}";
            })
            .ToArray();
        return statuses.Length == 0 ? string.Empty : SystemLanguage.Select("音箱状态：", "Speaker state: ") + string.Join(" · ", statuses);
    }

    private void RefreshNetworkStatus()
    {
        var snapshot = _networkProfiles.GetStatus();
        IsPrivateNetwork = snapshot.IsPrivate;
        NetworkSummary = snapshot.Summary;
    }

    private static void OpenNetworkSettings() => Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true });

    private void OnRendererSelectionChanged(object? sender, EventArgs eventArgs)
    {
        if (_suppressSelectionEvents || sender is not RendererItemViewModel renderer) return;
        NotifyRendererSelectionChanged();
        _ = ApplyRendererSelectionAsync(renderer);
    }

    private void OnRendererChannelAssignmentChanged(object? sender, EventArgs eventArgs)
    {
        if (_suppressSelectionEvents) return;
        NotifyRendererSelectionChanged();
        var revision = Interlocked.Increment(ref _stereoSelectionRevision);
        _ = ApplyStereoGroupAsync(revision);
    }

    private void OnRendererVolumeChanged(object? sender, EventArgs eventArgs)
    {
        if (_updatingStereoMasterVolume) return;
        UpdateStereoMasterVolumeFromSelection();
    }

    private void NotifyRendererSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedRendererCount));
        OnPropertyChanged(nameof(HasNoRenderers));
        OnPropertyChanged(nameof(RendererSelectionText));
        OnPropertyChanged(nameof(CanAdjustStereoMasterVolume));
        UpdateStereoMasterVolumeFromSelection();
    }

    private void UpdateStereoMasterVolumeFromSelection()
    {
        var selected = GetVolumeTargets();
        if (selected.Length == 0) return;
        SetStereoMasterVolume(selected.Max(r => r.Volume));
    }

    private RendererItemViewModel[] GetVolumeTargets() =>
        [.. Renderers.Where(r => IsStereoSplitMode ? r.IsLeftChannel || r.IsRightChannel : r.IsSelected)];

    private void SetStereoMasterVolume(double value)
    {
        if (!SetField(ref _stereoMasterVolume, Math.Clamp(value, 0, 100), nameof(StereoMasterVolume))) return;
        OnPropertyChanged(nameof(StereoMasterVolumeText));
    }

    private void SetRendererSelected(RendererItemViewModel renderer, bool isSelected)
    {
        _suppressSelectionEvents = true;
        try { renderer.IsSelected = isSelected; }
        finally { _suppressSelectionEvents = false; }
        NotifyRendererSelectionChanged();
    }

    private void ClearRendererSelection()
    {
        _suppressSelectionEvents = true;
        try
        {
            foreach (var renderer in Renderers)
            {
                renderer.IsSelected = false;
                renderer.IsLeftChannel = false;
                renderer.IsRightChannel = false;
            }
        }
        finally { _suppressSelectionEvents = false; }
        NotifyRendererSelectionChanged();
    }

    private void ClearRendererAssignment(RendererItemViewModel renderer)
    {
        _suppressSelectionEvents = true;
        try
        {
            renderer.IsSelected = false;
            renderer.IsLeftChannel = false;
            renderer.IsRightChannel = false;
        }
        finally { _suppressSelectionEvents = false; }
        NotifyRendererSelectionChanged();
    }

    private void RaiseMiPlayPlaybackControlStateChanged()
    {
        OnPropertyChanged(nameof(MiPlayPlaybackControlText));
        OnPropertyChanged(nameof(MiPlayPlaybackControlToolTip));
        OnPropertyChanged(nameof(MiPlayPlaybackControlGlyph));
        ToggleMiPlayPlaybackCommand.RaiseCanExecuteChanged();
    }

    private void NotifyCastStateChanged()
    {
        UpdateCastDurationState(IsCasting);
        SpeakerPlaybackStatusText = GetSpeakerPlaybackStatusText();
        SyncActiveCastSpeakers();
        foreach (var renderer in Renderers) renderer.IsSelectionEnabled = !IsBusy;
        if (!IsCasting) ProfileText = SelectedTransportProfileText;
        OnPropertyChanged(nameof(IsCasting));
        OnPropertyChanged(nameof(CastingStatusVisibility));
        OnPropertyChanged(nameof(InactiveStatusVisibility));
        OnPropertyChanged(nameof(CanUseProcessCapture));
        OnPropertyChanged(nameof(CanUseSpeakerOnlyPlayback));
        OnPropertyChanged(nameof(CanUseStereoSplit));
        OnPropertyChanged(nameof(MiPlayPlaybackControlVisibility));
        RefreshSourcesCommand.RaiseCanExecuteChanged();
        RaiseMiPlayPlaybackControlStateChanged();
    }

    private void UpdateCastDurationState(bool isCasting)
    {
        if (isCasting)
        {
            if (_castDurationStopwatch.IsRunning) return;
            _castDurationStopwatch.Restart();
            CastDurationText = "00:00";
            _castDurationTimer.Start();
            return;
        }
        if (!_castDurationStopwatch.IsRunning) return;
        _castDurationTimer.Stop();
        _castDurationStopwatch.Reset();
        CastDurationText = "00:00";
    }

    private void OnCastDurationTimerTick(DispatcherQueueTimer sender, object args)
    {
        var elapsed = _castDurationStopwatch.Elapsed;
        var totalHours = (long)elapsed.TotalHours;
        CastDurationText = totalHours > 0
            ? $"{totalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private async Task SaveSettingsAsync(AppSettings settings, string label)
    {
        var entered = false;
        try
        {
            await _settingsSaveGate.WaitAsync(_lifetime.Token);
            entered = true;
            await _engine.SettingsStore.SaveAsync(settings, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _engine.Logger.Error(SystemLanguage.Select($"保存 {label} 设置失败", $"Failed to save {label} setting"), exception);
            await RunOnUiAsync(() => ErrorText = exception.Message);
        }
        finally
        {
            if (entered) _settingsSaveGate.Release();
        }
    }

    private async Task PeriodicRefreshAsync(CancellationToken cancellationToken)
    {
        var initialDiscoveryRetry = TimeSpan.FromSeconds(30);
        var maximumDiscoveryRetry = TimeSpan.FromMinutes(5);
        var discoveryRetry = initialDiscoveryRetry;
        var nextDiscoveryRetryAt = DateTimeOffset.UtcNow + discoveryRetry;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                RefreshNetworkStatus();
                var pending = _engine.GetPendingMiPlayRejoins();
                if (pending.Count > 0)
                {
                    if (await _discoveryGate.WaitAsync(0, cancellationToken))
                    {
                        IReadOnlyList<RendererDevice> found;
                        try { found = await _engine.DiscoverRenderersAsync(cancellationToken); }
                        finally { _discoveryGate.Release(); }

                        foreach (var (device, route) in pending)
                        {
                            var match = found.FirstOrDefault(d => string.Equals(d.Udn, device.Udn, StringComparison.OrdinalIgnoreCase));
                            if (match is null) continue;
                            await RunOnUiAsync(() =>
                            {
                                Renderers.FirstOrDefault(r => string.Equals(r.Udn, match.Udn, StringComparison.OrdinalIgnoreCase))?.UpdateDevice(match);
                            });
                            await _engine.TryRejoinPendingMiPlayMemberAsync(match, route, cancellationToken);
                        }
                    }
                    discoveryRetry = initialDiscoveryRetry;
                    nextDiscoveryRetryAt = DateTimeOffset.UtcNow + discoveryRetry;
                    continue;
                }
                if (IsCasting || Renderers.Any(r => !IsLocalSpeaker(r.Device)))
                {
                    discoveryRetry = initialDiscoveryRetry;
                    nextDiscoveryRetryAt = DateTimeOffset.UtcNow + discoveryRetry;
                    continue;
                }
                if (DateTimeOffset.UtcNow < nextDiscoveryRetryAt) continue;
                await RefreshRenderersAsync();
                discoveryRetry = TimeSpan.FromSeconds(Math.Min(discoveryRetry.TotalSeconds * 2, maximumDiscoveryRetry.TotalSeconds));
                nextDiscoveryRetryAt = DateTimeOffset.UtcNow + discoveryRetry;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
        {
            completion.TrySetException(new InvalidOperationException(SystemLanguage.Select("WinUI 调度队列已经关闭。", "The WinUI dispatcher queue is closed.")));
        }
        return completion.Task;
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        var pendingOffset = Interlocked.Exchange(ref _timeOffsetApplyCts, null);
        if (pendingOffset is not null)
        {
            try { pendingOffset.Cancel(); } catch { }
            pendingOffset.Dispose();
        }
        _castDurationTimer.Stop();
        _castDurationTimer.Tick -= OnCastDurationTimerTick;
        _engine.DlnaDiagnosticsChanged -= OnEngineDlnaDiagnosticsChanged;
        _engine.MiPlayDiagnosticsChanged -= OnEngineMiPlayDiagnosticsChanged;
        _engine.MiPlayMemberRecovered -= OnEngineMiPlayMemberRecovered;
        _engine.MiPlayMemberFailed -= OnEngineMiPlayMemberFailed;
        if (_periodicRefresh is not null)
        {
            try { await _periodicRefresh; }
            catch (OperationCanceledException) { }
        }
        await StopCastingAsync();
        foreach (var renderer in Renderers)
        {
            renderer.SelectionChanged -= OnRendererSelectionChanged;
            renderer.ChannelAssignmentChanged -= OnRendererChannelAssignmentChanged;
            renderer.VolumeChanged -= OnRendererVolumeChanged;
            renderer.Dispose();
        }
        _lifetime.Dispose();
        _discoveryGate.Dispose();
        _selectionGate.Dispose();
        _settingsSaveGate.Dispose();
    }

    private sealed class EngineRendererVolumeAdapter(ICastEngine engine) : IRendererController
    {
        public Task<string> GetSinkProtocolInfoAsync(RendererDevice device, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task SetTransportUriAsync(RendererDevice device, Uri streamUri, StreamProfile profile, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task PlayAsync(RendererDevice device, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StopAsync(RendererDevice device, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TransportStatus> GetTransportStatusAsync(RendererDevice device, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int?> GetVolumeAsync(RendererDevice device, CancellationToken cancellationToken) =>
            engine.GetRendererVolumeAsync(device, cancellationToken);

        public Task SetVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken) =>
            engine.SetRendererVolumeAsync(device, volume, cancellationToken);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
