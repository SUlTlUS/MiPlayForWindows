using DLNACast.App.ViewModels;
using DLNACast.Core.Engine;
using DLNACast.Core.Platform;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace DLNACast.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private const string SingleInstanceMutexName = @"Local\MiPlayCast.SingleInstance.v1";
    private const string ActivateExistingEventName = @"Local\MiPlayCast.ActivateExisting.v1";

    private TrayIconService? _trayIcon;
    private TrayMenuWindow? _trayMenu;
    private QuickSpeakerWindow? _quickSpeakerWindow;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private ICastEngine? _engine;
    private DispatcherQueue? _dispatcherQueue;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEvent? _shutdownEvent;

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
            StartupTrace.Write("OnLaunched: another MiPlay Cast instance is already running; signaling it to activate");
            try
            {
                using var existingActivate = EventWaitHandle.OpenExisting(ActivateExistingEventName);
                existingActivate.Set();
            }
            catch (Exception ex)
            {
                StartupTrace.Write("OnLaunched: failed to signal existing instance", ex);
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateExistingEventName);
        _shutdownEvent = new ManualResetEvent(false);
        StartActivationListener();

        var startMinimized = WindowsStartupManager.HasMinimizedArgument(Environment.GetCommandLineArgs());
        _engine = CastEngineFactory.CreateDefault();
        _viewModel = new MainViewModel(
            _engine,
            _dispatcherQueue);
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

    private void StartActivationListener()
    {
        var activateEvent = _activateEvent;
        var shutdownEvent = _shutdownEvent;
        var dispatcher = _dispatcherQueue;
        if (activateEvent is null || shutdownEvent is null || dispatcher is null) return;

        var listener = new Thread(() =>
        {
            WaitHandle[] handles = [activateEvent, shutdownEvent];
            while (true)
            {
                var signaled = WaitHandle.WaitAny(handles);
                if (signaled == 1) break;
                dispatcher.TryEnqueue(ShowMainWindow);
            }
        })
        {
            IsBackground = true,
            Name = "MiPlayCast.SingleInstanceActivation"
        };
        listener.Start();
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
            try { _shutdownEvent?.Set(); } catch { }
            _activateEvent?.Dispose();
            _activateEvent = null;
            _shutdownEvent?.Dispose();
            _shutdownEvent = null;
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            Exit();
        }
    }
}
