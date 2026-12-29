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
            var routingEngine = new AudioInputRoutingEngine(deviceService);
            var outputSplitterEngine = new OutputSplitterEngine(deviceService);
            var sessionService = new AudioSessionService(deviceService);
            var persistenceService = new RoutePersistenceService();

            _mainViewModel = new MainViewModel(
                deviceService,
                routingEngine,
                outputSplitterEngine,
                sessionService,
                persistenceService,
                Dispatcher);

            var window = new MainWindow
            {
                DataContext = _mainViewModel
            };

            MainWindow = window;
            window.Show();

            _mainViewModel.Initialize();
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

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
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
        {
            LogFatalError(ex);
        }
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
