using DLNACast.App.ViewModels;
using DLNACast.Core.Audio;
using DLNACast.Core.Engine;
using DLNACast.Core.Platform;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace DLNACast.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private const string SingleInstanceMutexName = @"Local\MiPlayCast.SingleInstance.v1";

    private TrayIconService? _trayIcon;
    private TrayMenuWindow? _trayMenu;
    private QuickSpeakerWindow? _quickSpeakerWindow;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private ICastEngine? _engine;
    private Mutex? _singleInstanceMutex;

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
        _singleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            StartupTrace.Write("OnLaunched: another MiPlay Cast instance is already running; exiting cleanly");
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }

        // Recover Windows default audio endpoint if a prior run crashed while routed to a virtual speaker.
        WindowsLocalOutputManager.RestoreOrphanedSystemRouteIfNeeded();

        var startMinimized = WindowsStartupManager.HasMinimizedArgument(Environment.GetCommandLineArgs());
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

        if (startMinimized)
        {
            _ = _mainWindow.EnsureInitializedAsync();
            StartupTrace.Write("OnLaunched: started minimized in system tray");
        }
        else
        {
            _mainWindow.Activate();
            StartupTrace.Write("OnLaunched: main window activated");
        }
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
            try
            {
                if (_viewModel is not null) await _viewModel.DisposeAsync();
            }
            catch (Exception ex)
            {
                StartupTrace.Write("ExitApplicationAsync: ViewModel.DisposeAsync failed", ex);
            }
            try
            {
                if (_engine is not null) await _engine.DisposeAsync();
            }
            catch (Exception ex)
            {
                StartupTrace.Write("ExitApplicationAsync: Engine.DisposeAsync failed", ex);
            }
        }
        finally
        {
            _trayIcon?.Dispose();
            _trayMenu?.Close();
            _quickSpeakerWindow?.Close();
            _mainWindow?.Close();
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            Exit();
        }
    }
}
