using DLNACast.App.ViewModels;
using DLNACast.Core.Audio;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace DLNACast.App;

public sealed partial class MainWindow : Microsoft.UI.Xaml.Window
{
    private const double InitialWidthInDips = 1080;
    private const double InitialHeightInDips = 800;
    private const double WorkAreaMarginInDips = 48;

    private const double MinWaveScaleY = 0.16;
    private const double StaticWaveScaleY = 0.35;

    private readonly MainViewModel _viewModel;
    private readonly App _application;
    private readonly AppWindow _appWindow;
    private readonly DispatcherQueueTimer _spectrumTimer;
    private readonly ScaleTransform[] _waveBarScales;
    private readonly float[] _smoothedSpectrum = new float[AudioSpectrumMonitor.BandCount];
    private bool _initialized;
    private bool _waveformAnimationRunning;
    private bool _isVirtualDriverDialogOpen;

    public MainWindow(MainViewModel viewModel, App application)
    {
        StartupTrace.Write("MainWindow: before InitializeComponent");
        InitializeComponent();
        StartupTrace.Write("MainWindow: after InitializeComponent");
        _viewModel = viewModel;
        _application = application;
        _waveBarScales =
        [
            ActiveWaveScale1,
            ActiveWaveScale2,
            ActiveWaveScale3,
            ActiveWaveScale4,
            ActiveWaveScale5,
        ];
        _spectrumTimer = DispatcherQueue.CreateTimer();
        _spectrumTimer.Interval = TimeSpan.FromMilliseconds(33);
        _spectrumTimer.IsRepeating = true;
        _spectrumTimer.Tick += OnSpectrumTimerTick;
        Root.DataContext = viewModel;
        Root.SizeChanged += OnRootSizeChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.VirtualDriverInstallPromptRequested += OnVirtualDriverInstallPromptRequested;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();

        var windowHandle = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(windowHandle);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Title = "MiPlay Cast";
        var appIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "MiPlay.ico");
        if (File.Exists(appIconPath)) _appWindow.SetIcon(appIconPath);
        _appWindow.Resize(GetInitialWindowSize(windowHandle, windowId));
        _appWindow.Closing += OnClosing;
        Activated += OnActivated;
        StartupTrace.Write("MainWindow: constructor complete");
    }

    private async void OnExportLogsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.Desktop,
                SuggestedFileName = $"MiPlayCast-logs-{DateTime.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add("ZIP", [".zip"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var exported = await _viewModel.ExportLogsAsync(file.Path);
            if (!exported) return;

            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.Path}\"")
                {
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
        }
        catch (Exception ex)
        {
            _viewModel.ReportInitializationFailure(ex);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.IsCasting)) UpdateWaveformAnimation();
    }

    private void OnVirtualDriverInstallPromptRequested(object? sender, EventArgs args)
    {
        if (_isVirtualDriverDialogOpen || Root.XamlRoot is null) return;
        _isVirtualDriverDialogOpen = true;
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (Root.XamlRoot is null) return;
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = _viewModel.Text.VirtualDriverDialogTitle,
                    Content = _viewModel.Text.VirtualDriverDialogMessage,
                    PrimaryButtonText = _viewModel.Text.DownloadVbCable,
                    CloseButtonText = _viewModel.Text.Later,
                    DefaultButton = ContentDialogButton.Primary,
                };

                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    _viewModel.OpenVbCableDownload();
                }
            }
            finally
            {
                _isVirtualDriverDialogOpen = false;
            }
        });
    }

    private void UpdateWaveformAnimation()
    {
        if (!_viewModel.IsCasting)
        {
            _spectrumTimer.Stop();
            _waveformAnimationRunning = false;
            ResetWaveformBars(MinWaveScaleY);
            return;
        }

        if (!AreAnimationsEnabled())
        {
            _spectrumTimer.Stop();
            _waveformAnimationRunning = false;
            ResetWaveformBars(StaticWaveScaleY);
            return;
        }

        if (_waveformAnimationRunning) return;
        _waveformAnimationRunning = true;
        _spectrumTimer.Start();
    }

    private void OnSpectrumTimerTick(DispatcherQueueTimer sender, object args)
    {
        Span<float> rawLevels = stackalloc float[AudioSpectrumMonitor.BandCount];
        _viewModel.CopyAudioSpectrumLevels(rawLevels);

        for (var i = 0; i < _waveBarScales.Length; i++)
        {
            var target = rawLevels[i];
            var current = _smoothedSpectrum[i];
            var factor = target > current ? 0.55f : 0.22f;
            current += (target - current) * factor;
            if (current < 0.005f) current = 0f;
            _smoothedSpectrum[i] = current;
            _waveBarScales[i].ScaleY = MinWaveScaleY + (1.0 - MinWaveScaleY) * current;
        }
    }

    private void ResetWaveformBars(double scaleY)
    {
        Array.Clear(_smoothedSpectrum);
        for (var i = 0; i < _waveBarScales.Length; i++)
        {
            _waveBarScales[i].ScaleY = scaleY;
        }
    }

    private static bool AreAnimationsEnabled()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    private static SizeInt32 GetInitialWindowSize(nint windowHandle, WindowId windowId)
    {
        var dpi = GetDpiForWindow(windowHandle);
        var scale = dpi == 0 ? 1d : dpi / 96d;
        var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var margin = (int)Math.Ceiling(WorkAreaMarginInDips * scale);
        var desiredWidth = (int)Math.Round(InitialWidthInDips * scale);
        var desiredHeight = (int)Math.Round(InitialHeightInDips * scale);
        var availableWidth = Math.Max(1, workArea.Width - margin);
        var availableHeight = Math.Max(1, workArea.Height - margin);

        return new SizeInt32(
            Math.Min(desiredWidth, availableWidth),
            Math.Min(desiredHeight, availableHeight));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint windowHandle);

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var useNarrowLayout = args.NewSize.Width < 900;
        PageLayout.Width = Math.Min(1180, args.NewSize.Width);
        SideColumn.Width = useNarrowLayout
            ? new GridLength(0)
            : new GridLength(1, GridUnitType.Star);
        DeviceListScrollViewer.MaxHeight = Math.Max(
            180,
            args.NewSize.Height - (useNarrowLayout ? 280 : 390));
        Grid.SetColumnSpan(WorkflowPanel, useNarrowLayout ? 2 : 1);
        Grid.SetRow(DevicePanel, useNarrowLayout ? 2 : 1);
        Grid.SetColumn(DevicePanel, useNarrowLayout ? 0 : 1);
        Grid.SetColumnSpan(DevicePanel, useNarrowLayout ? 2 : 1);
    }

    private async void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        await EnsureInitializedAsync();
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        StartupTrace.Write("MainWindow: initialization begin");
        try
        {
            await _viewModel.InitializeAsync();
            StartupTrace.Write("MainWindow: initialization complete");
        }
        catch (Exception exception)
        {
            StartupTrace.Write("MainWindow: initialization failed", exception);
            _viewModel.ReportInitializationFailure(exception);
        }
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_application.IsExiting)
        {
            _spectrumTimer.Stop();
            _waveformAnimationRunning = false;
            ResetWaveformBars(MinWaveScaleY);
            return;
        }
        args.Cancel = true;
        sender.Hide();
    }

    public void ShowAndActivate()
    {
        _appWindow.Show();
        Activate();
    }
}
