using DLNACast.App.ViewModels;
using DLNACast.Core.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace DLNACast.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private TrayIconService? _trayIcon;
    private TrayMenuWindow? _trayMenu;
    private QuickSpeakerWindow? _quickSpeakerWindow;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private ICastEngine? _engine;

    public bool IsExiting { get; private set; }

    public App()
    {
        StartupTrace.Write("App constructor: before InitializeComponent");
        UnhandledException += OnUnhandledException;
        InitializeComponent();
        StartupTrace.Write("App constructor: after InitializeComponent");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupTrace.Write("OnLaunched: begin");
        _engine = CastEngineFactory.CreateDefault();
        _viewModel = new MainViewModel(
            _engine,
            DispatcherQueue.GetForCurrentThread());
        StartupTrace.Write("OnLaunched: headless engine and view model created");

        _mainWindow = new MainWindow(_viewModel, this);
        StartupTrace.Write("OnLaunched: main window created");
        _quickSpeakerWindow = new QuickSpeakerWindow(_viewModel, this);
        StartupTrace.Write("OnLaunched: quick speaker window created");
        _trayMenu = new TrayMenuWindow(ShowMainWindow, _viewModel.StopCastingAsync, ExitApplicationAsync);
        StartupTrace.Write("OnLaunched: tray menu created");
        _trayIcon = new TrayIconService(
            WindowNative.GetWindowHandle(_mainWindow),
            ShowQuickSpeakerWindow,
            ShowTrayMenu);
        StartupTrace.Write("OnLaunched: tray icon created");
        _mainWindow.Activate();
        StartupTrace.Write("OnLaunched: main window activated");
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args) =>
        StartupTrace.Write($"Unhandled WinUI exception: {args.Message}", args.Exception);

    public void ShowMainWindow() => _mainWindow?.ShowAndActivate();

    private void ShowQuickSpeakerWindow(int x, int y) => _quickSpeakerWindow?.ShowAt(x, y);

    private void ShowTrayMenu(int x, int y) => _trayMenu?.ShowAt(x, y);

    public async Task ExitApplicationAsync()
    {
        if (IsExiting) return;
        IsExiting = true;
        try
        {
            if (_viewModel is not null) await _viewModel.DisposeAsync();
            if (_engine is not null) await _engine.DisposeAsync();
        }
        finally
        {
            _trayIcon?.Dispose();
            _trayMenu?.Close();
            _quickSpeakerWindow?.Close();
            _mainWindow?.Close();
            Exit();
        }
    }
}
