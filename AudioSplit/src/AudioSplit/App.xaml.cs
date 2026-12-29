using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AudioSplit.Services;
using AudioSplit.ViewModels;
using AudioSplit.Views;

namespace AudioSplit;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private MainViewModel? _mainViewModel;
    private TrayIconService? _trayService;
    private bool _allowClose;
    private bool _shownTrayTip;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\AudioSplit_SingleInstance_Mutex", out bool isNewInstance);
        if (!isNewInstance)
        {
            MessageBox.Show(
                "AudioSplit is already running.",
                "AudioSplit",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            var deviceService = new AudioDeviceService();
            var endpointVolumeService = new EndpointVolumeService(deviceService);
            var routingEngine = new AudioInputRoutingEngine(deviceService);
            var outputSplitterEngine = new OutputSplitterEngine(deviceService);
            var sessionService = new AudioSessionService(deviceService);
            var persistenceService = new RoutePersistenceService();

            _mainViewModel = new MainViewModel(
                deviceService,
                endpointVolumeService,
                routingEngine,
                outputSplitterEngine,
                sessionService,
                persistenceService,
                Dispatcher);

            var window = new MainWindow
            {
                DataContext = _mainViewModel
            };

            window.Closing += OnMainWindowClosing;
            window.StateChanged += OnMainWindowStateChanged;

            _trayService = new TrayIconService();
            _trayService.ShowRequested += () => Dispatcher.BeginInvoke(RestoreMainWindow);
            _trayService.ToggleMasterMuteRequested += () => _mainViewModel?.ToggleMasterMute();
            _trayService.StopAllSplitsRequested += () => _mainViewModel?.StopAllSplitRoutesFromTray();
            _trayService.SetDefaultOutputRequested += id => _mainViewModel?.SetDefaultOutputById(id);
            _trayService.ExitRequested += () => Dispatcher.BeginInvoke(ForceExit);

            _mainViewModel.TrayStateChanged += SyncTrayState;

            MainWindow = window;
            window.Show();

            _mainViewModel.Initialize();
            SyncTrayState();
        }
        catch (Exception ex)
        {
            LogFatalError(ex);
            MessageBox.Show(
                $"Failed to initialize Windows Core Audio services.\n\n{ex.Message}",
                "AudioSplit Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void SyncTrayState()
    {
        if (_trayService is null || _mainViewModel is null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_trayService is null || _mainViewModel is null) return;
            _trayService.UpdateState(
                _mainViewModel.MasterMuted,
                _mainViewModel.ActiveSplitCount,
                _mainViewModel.OutputDevices);
        });
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || _mainViewModel is null || !_mainViewModel.MinimizeToTray)
            return;

        e.Cancel = true;
        MainWindow?.Hide();
        if (!_shownTrayTip)
        {
            _shownTrayTip = true;
            _trayService?.ShowBalloon("AudioSplit", "Still running in the system tray. Right-click the icon for quick mute, device switching, or Exit.");
        }
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        if (MainWindow is { WindowState: WindowState.Minimized } &&
            _mainViewModel is { MinimizeToTray: true })
        {
            MainWindow.Hide();
        }
    }

    private void RestoreMainWindow()
    {
        if (MainWindow is null) return;
        MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized)
            MainWindow.WindowState = WindowState.Normal;
        MainWindow.Activate();
    }

    private void ForceExit()
    {
        _allowClose = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_mainViewModel is not null)
                _mainViewModel.TrayStateChanged -= SyncTrayState;
            _trayService?.Dispose();
            _mainViewModel?.Dispose();
        }
        catch
        {
            // Swallow disposal exceptions on shutdown so audio hardware releases cleanly.
        }

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogFatalError(e.Exception);
        _mainViewModel?.ReportError($"Unexpected UI error: {e.Exception.Message}");
        e.Handled = true;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogFatalError(ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogFatalError(e.Exception);
        e.SetObserved();
    }

    private static void LogFatalError(Exception ex)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AudioSplit",
                "logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "error.log");
            File.AppendAllText(logPath, $"[{DateTime.UtcNow:O}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Avoid secondary errors while logging.
        }
    }
}
