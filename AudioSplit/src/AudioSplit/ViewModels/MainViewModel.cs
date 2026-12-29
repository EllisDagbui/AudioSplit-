using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using AudioSplit.Models;
using AudioSplit.Services;

namespace AudioSplit.ViewModels;

public enum ActiveSection
{
    InputRouting,
    AppRouting,
    Devices
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AudioDeviceService _deviceService;
    private readonly AudioInputRoutingEngine _routingEngine;
    private readonly AudioSessionService _sessionService;
    private readonly RoutePersistenceService _persistenceService;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _sessionRefreshDebounce;
    private readonly DispatcherTimer _deviceRefreshDebounce;

    private ActiveSection _selectedSection = ActiveSection.InputRouting;
    private AudioDeviceInfo? _selectedInputDevice;
    private string? _errorBannerMessage;
    private string? _infoBannerMessage;
    private int _selectedLatencyMs = 40;
    private bool _feedbackGuardEnabled = true;
    private bool _isDisposed;

    public ObservableCollection<AudioDeviceInfo> InputDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = new();
    public ObservableCollection<DeviceSelectionItem> OutputTargetsForNewRoute { get; } = new();
    public ObservableCollection<AudioInputRoute> ActiveRoutes { get; } = new();
    public ObservableCollection<AudioSessionInfo> AudioSessions { get; } = new();
    public ObservableCollection<OutputChoiceOption> AppOutputOptions { get; } = new();
    public ObservableCollection<string> DeviceActivityLog { get; } = new();

    public IReadOnlyList<int> LatencyOptions { get; } = new[] { 20, 30, 40, 60, 80, 120 };

    public bool IsInputRoutingSelected
    {
        get => _selectedSection == ActiveSection.InputRouting;
        set { if (value) SelectedSection = ActiveSection.InputRouting; }
    }

    public bool IsAppRoutingSelected
    {
        get => _selectedSection == ActiveSection.AppRouting;
        set { if (value) SelectedSection = ActiveSection.AppRouting; }
    }

    public bool IsDevicesSelected
    {
        get => _selectedSection == ActiveSection.Devices;
        set { if (value) SelectedSection = ActiveSection.Devices; }
    }

    public ActiveSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(IsInputRoutingSelected));
                OnPropertyChanged(nameof(IsAppRoutingSelected));
                OnPropertyChanged(nameof(IsDevicesSelected));
            }
        }
    }

    public AudioDeviceInfo? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (SetProperty(ref _selectedInputDevice, value))
            {
                UpdateFeedbackPairFlags();
                SaveConfig();
            }
        }
    }

    public int SelectedLatencyMs
    {
        get => _selectedLatencyMs;
        set
        {
            if (SetProperty(ref _selectedLatencyMs, value))
            {
                _routingEngine.TargetLatencyMs = value;
                SaveConfig();
            }
        }
    }

    public bool FeedbackGuardEnabled
    {
        get => _feedbackGuardEnabled;
        set
        {
            if (SetProperty(ref _feedbackGuardEnabled, value))
            {
                _routingEngine.FeedbackGuardEnabled = value;
                SaveConfig();
            }
        }
    }

    public string? ErrorBannerMessage
    {
        get => _errorBannerMessage;
        set => SetProperty(ref _errorBannerMessage, value);
    }

    public string? InfoBannerMessage
    {
        get => _infoBannerMessage;
        set => SetProperty(ref _infoBannerMessage, value);
    }

    public int ActiveRouteCount => ActiveRoutes.Count(r => r.Status == RouteStatus.Active);
    public int PlayingAppCount => AudioSessions.Count(s => s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive);
    public string PerAppBackendLabel => _sessionService.RoutingBackendInfo;
    public bool IsPerAppRoutingSupported => _sessionService.IsPerAppRoutingSupported;

    public ICommand AddAndStartSelectedRoutesCommand { get; }
    public ICommand ToggleRouteCommand { get; }
    public ICommand RemoveRouteCommand { get; }
    public ICommand StopAllRoutesCommand { get; }
    public ICommand RefreshDevicesCommand { get; }
    public ICommand RefreshSessionsCommand { get; }
    public ICommand ResetAppRouteCommand { get; }
    public ICommand ResetAllAppRoutesCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand DismissInfoCommand { get; }
    public ICommand ClearLogCommand { get; }

    public MainViewModel(
        AudioDeviceService deviceService,
        AudioInputRoutingEngine routingEngine,
        AudioSessionService sessionService,
        RoutePersistenceService persistenceService,
        Dispatcher dispatcher)
    {
        _deviceService = deviceService;
        _routingEngine = routingEngine;
        _sessionService = sessionService;
        _persistenceService = persistenceService;
        _dispatcher = dispatcher;

        _meterTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _meterTimer.Tick += (_, _) => OnMeterTick();

        _sessionRefreshDebounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _sessionRefreshDebounce.Tick += (_, _) =>
        {
            _sessionRefreshDebounce.Stop();
            RefreshSessions();
        };

        _deviceRefreshDebounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _deviceRefreshDebounce.Tick += (_, _) =>
        {
            _deviceRefreshDebounce.Stop();
            RefreshDevices();
            RefreshSessions();
        };

        AddAndStartSelectedRoutesCommand = new RelayCommand(AddAndStartSelectedRoutes, CanStartSelectedRoutes);
        ToggleRouteCommand = new RelayCommand(p => { if (p is AudioInputRoute r) ToggleRoute(r); });
        RemoveRouteCommand = new RelayCommand(p => { if (p is AudioInputRoute r) RemoveRoute(r); });
        StopAllRoutesCommand = new RelayCommand(StopAllRoutes, () => ActiveRoutes.Any(r => r.IsActive));
        RefreshDevicesCommand = new RelayCommand(() => { RefreshDevices(); RefreshSessions(); });
        RefreshSessionsCommand = new RelayCommand(RefreshSessions);
        ResetAppRouteCommand = new RelayCommand(p => { if (p is AudioSessionInfo s) ResetAppRoute(s); });
        ResetAllAppRoutesCommand = new RelayCommand(ResetAllAppRoutes);
        DismissErrorCommand = new RelayCommand(() => ErrorBannerMessage = null);
        DismissInfoCommand = new RelayCommand(() => InfoBannerMessage = null);
        ClearLogCommand = new RelayCommand(() => DeviceActivityLog.Clear());

        _deviceService.DevicesChanged += OnDevicesChangedFromCoreAudio;
        _deviceService.ActivityLogged += OnActivityLogged;
        _routingEngine.RouteError += OnRouteError;
        _routingEngine.FeedbackAutoMuted += OnFeedbackAutoMuted;
        _sessionService.SessionsChanged += OnSessionsChangedFromCoreAudio;
    }

    public void Initialize()
    {
        AppSettingsConfig config = _persistenceService.Load();
        _selectedLatencyMs = LatencyOptions.Contains(config.LatencyMs) ? config.LatencyMs : 40;
        _feedbackGuardEnabled = config.FeedbackGuardEnabled;
        _routingEngine.TargetLatencyMs = _selectedLatencyMs;
        _routingEngine.FeedbackGuardEnabled = _feedbackGuardEnabled;
        OnPropertyChanged(nameof(SelectedLatencyMs));
        OnPropertyChanged(nameof(FeedbackGuardEnabled));

        RefreshDevices();

        if (!string.IsNullOrWhiteSpace(config.LastSelectedInputDeviceId))
        {
            AudioDeviceInfo? restored = InputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, config.LastSelectedInputDeviceId, StringComparison.OrdinalIgnoreCase));
            if (restored is not null)
                SelectedInputDevice = restored;
        }

        // Restore previously saved routes in Stopped state so the user intentionally starts live mic monitoring
        // (avoids sudden acoustic feedback squeals on launch).
        foreach (SavedInputRoute saved in config.SavedInputRoutes)
        {
            AudioDeviceInfo? input = InputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, saved.InputDeviceId, StringComparison.OrdinalIgnoreCase));
            AudioDeviceInfo? output = OutputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, saved.OutputDeviceId, StringComparison.OrdinalIgnoreCase));

            if (input is null || output is null)
                continue;

            AudioInputRoute route = CreateRouteModel(input, output, saved.Volume, saved.IsMuted);
            ActiveRoutes.Add(route);
        }

        RefreshSessions();
        AppendLog($"Audio engine ready · {InputDevices.Count} inputs, {OutputDevices.Count} outputs.");

        if (!_sessionService.IsPerAppRoutingSupported)
        {
            InfoBannerMessage = $"Per-app output redirection notice: {_sessionService.RoutingBackendInfo}";
        }

        _meterTimer.Start();
    }

    public void ReportError(string message)
    {
        _dispatcher.BeginInvoke(() => ErrorBannerMessage = message);
    }

    private void RefreshDevices()
    {
        IReadOnlyList<AudioDeviceInfo> inputs = _deviceService.GetInputDevices();
        IReadOnlyList<AudioDeviceInfo> outputs = _deviceService.GetOutputDevices();

        string? prevInputId = SelectedInputDevice?.Id;
        var prevCheckedOutputIds = OutputTargetsForNewRoute
            .Where(x => x.IsSelected)
            .Select(x => x.Device.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        InputDevices.Clear();
        foreach (AudioDeviceInfo dev in inputs)
            InputDevices.Add(dev);

        OutputDevices.Clear();
        foreach (AudioDeviceInfo dev in outputs)
            OutputDevices.Add(dev);

        OutputTargetsForNewRoute.Clear();
        foreach (AudioDeviceInfo dev in outputs)
        {
            OutputTargetsForNewRoute.Add(new DeviceSelectionItem
            {
                Device = dev,
                IsSelected = prevCheckedOutputIds.Contains(dev.Id)
            });
        }

        // Prevent WPF ComboBox from pushing null/default back into live OS app routes while options rebuild.
        foreach (AudioSessionInfo s in AudioSessions)
            s.OutputDeviceChangedByUser = null;

        try
        {
            AppOutputOptions.Clear();
            AppOutputOptions.Add(new OutputChoiceOption
            {
                DeviceId = null,
                DisplayName = "System Default"
            });
            foreach (AudioDeviceInfo dev in outputs)
            {
                AppOutputOptions.Add(new OutputChoiceOption
                {
                    DeviceId = dev.Id,
                    DisplayName = dev.FriendlyName
                });
            }
        }
        finally
        {
            foreach (AudioSessionInfo s in AudioSessions)
                s.OutputDeviceChangedByUser = OnAppOutputDeviceChanged;
        }

        if (prevInputId is not null)
        {
            SelectedInputDevice = InputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, prevInputId, StringComparison.OrdinalIgnoreCase))
                ?? InputDevices.FirstOrDefault();
        }
        else
        {
            SelectedInputDevice = InputDevices.FirstOrDefault(d => d.IsDefaultConsole)
                ?? InputDevices.FirstOrDefault();
        }

        UpdateFeedbackPairFlags();
        OnPropertyChanged(nameof(ActiveRouteCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void RefreshSessions()
    {
        IReadOnlyList<AudioSessionInfo> sessions = _sessionService.EnumerateSessions();

        AudioSessions.Clear();
        foreach (AudioSessionInfo session in sessions)
        {
            session.OutputDeviceChangedByUser = OnAppOutputDeviceChanged;
            AudioSessions.Add(session);
        }

        OnPropertyChanged(nameof(PlayingAppCount));
    }

    private void UpdateFeedbackPairFlags()
    {
        AudioDeviceInfo? input = SelectedInputDevice;
        foreach (DeviceSelectionItem item in OutputTargetsForNewRoute)
        {
            item.IsPotentialFeedbackPair = input is not null && AudioMath.IsLikelyFeedbackPair(input, item.Device);
        }
    }

    private bool CanStartSelectedRoutes()
        => SelectedInputDevice is not null && OutputTargetsForNewRoute.Any(x => x.IsSelected);

    private void AddAndStartSelectedRoutes()
    {
        if (SelectedInputDevice is null)
            return;

        List<DeviceSelectionItem> targets = OutputTargetsForNewRoute.Where(x => x.IsSelected).ToList();
        if (targets.Count == 0)
            return;

        ErrorBannerMessage = null;
        int startedCount = 0;

        foreach (DeviceSelectionItem target in targets)
        {
            AudioInputRoute? existing = ActiveRoutes.FirstOrDefault(r =>
                string.Equals(r.InputDeviceId, SelectedInputDevice.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.OutputDeviceId, target.Device.Id, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                if (!existing.IsActive)
                {
                    if (_routingEngine.StartRoute(existing, out string? restartErr))
                        startedCount++;
                    else if (restartErr is not null)
                        ErrorBannerMessage = restartErr;
                }
                continue;
            }

            AudioInputRoute route = CreateRouteModel(SelectedInputDevice, target.Device, 1.0f, false);
            route.IsFeedbackWarning = target.IsPotentialFeedbackPair;

            ActiveRoutes.Add(route);
            if (_routingEngine.StartRoute(route, out string? err))
            {
                startedCount++;
                if (target.IsPotentialFeedbackPair)
                {
                    InfoBannerMessage = $"Warning: '{target.Device.FriendlyName}' shares hardware or loopback with '{SelectedInputDevice.FriendlyName}'. Use headphones to avoid feedback.";
                }
            }
            else if (err is not null)
            {
                ErrorBannerMessage = err;
            }
        }

        if (startedCount > 0)
            AppendLog($"Started {startedCount} route(s) from '{SelectedInputDevice.FriendlyName}'.");

        SaveConfig();
        OnPropertyChanged(nameof(ActiveRouteCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private AudioInputRoute CreateRouteModel(AudioDeviceInfo input, AudioDeviceInfo output, float volume, bool muted)
    {
        return new AudioInputRoute
        {
            InputDeviceId = input.Id,
            InputDeviceName = input.FriendlyName,
            OutputDeviceId = output.Id,
            OutputDeviceName = output.FriendlyName,
            Volume = volume,
            IsMuted = muted,
            IsFeedbackWarning = AudioMath.IsLikelyFeedbackPair(input, output),
            Status = RouteStatus.Stopped,
            StatusMessage = "Ready",
            VolumeOrMuteChanged = r =>
            {
                _routingEngine.UpdateRouteVolumeAndMute(r);
                SaveConfig();
            }
        };
    }

    private void ToggleRoute(AudioInputRoute route)
    {
        ErrorBannerMessage = null;
        if (route.IsActive)
        {
            _routingEngine.StopRoute(route);
            AppendLog($"Stopped route: {route.InputDeviceName} → {route.OutputDeviceName}");
        }
        else
        {
            // Clear previous auto-mute block when the user explicitly restarts a route.
            if (route.Status == RouteStatus.FeedbackBlocked)
                route.IsMuted = false;

            if (_routingEngine.StartRoute(route, out string? err))
                AppendLog($"Started route: {route.InputDeviceName} → {route.OutputDeviceName}");
            else if (err is not null)
                ErrorBannerMessage = err;
        }

        OnPropertyChanged(nameof(ActiveRouteCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void RemoveRoute(AudioInputRoute route)
    {
        _routingEngine.StopRoute(route);
        ActiveRoutes.Remove(route);
        AppendLog($"Removed route: {route.InputDeviceName} → {route.OutputDeviceName}");
        SaveConfig();
        OnPropertyChanged(nameof(ActiveRouteCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void StopAllRoutes()
    {
        _routingEngine.StopAll();
        AppendLog("Stopped all active input routes.");
        OnPropertyChanged(nameof(ActiveRouteCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void OnAppOutputDeviceChanged(AudioSessionInfo session, string? targetOutputDeviceId)
    {
        ErrorBannerMessage = null;
        if (!_sessionService.TryRedirectApplication(session, targetOutputDeviceId, out string? error))
        {
            ErrorBannerMessage = $"Failed to reroute '{session.DisplayName}': {error}";
            // Revert displayed assignment to match actual OS state.
            session.SetAssignedOutputSilent(null);
            return;
        }

        string destName = string.IsNullOrWhiteSpace(targetOutputDeviceId)
            ? "System Default"
            : OutputDevices.FirstOrDefault(d => string.Equals(d.Id, targetOutputDeviceId, StringComparison.OrdinalIgnoreCase))?.FriendlyName
              ?? targetOutputDeviceId;

        InfoBannerMessage = $"Routed '{session.DisplayName}' → {destName}.";
        AppendLog($"App route set: {session.DisplayName} (PID {session.ProcessId}) → {destName}");

        // Refresh sessions shortly after Windows migrates the stream.
        _sessionRefreshDebounce.Stop();
        _sessionRefreshDebounce.Start();
    }

    private void ResetAppRoute(AudioSessionInfo session)
    {
        session.AssignedOutputDeviceId = null;
    }

    private void ResetAllAppRoutes()
    {
        ErrorBannerMessage = null;
        if (!_sessionService.TryResetAllApplicationRoutes(out string? err))
        {
            ErrorBannerMessage = $"Failed to reset app routes: {err}";
            return;
        }

        InfoBannerMessage = "All application audio routes reset to Windows default.";
        AppendLog("Cleared all persisted per-application audio routes.");
        RefreshSessions();
    }

    private void OnMeterTick()
    {
        _routingEngine.PollPeakMeters();
        if (IsAppRoutingSelected)
        {
            _sessionService.PollSessionPeaks(AudioSessions);
            OnPropertyChanged(nameof(PlayingAppCount));
        }
    }

    private void OnDevicesChangedFromCoreAudio()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _deviceRefreshDebounce.Stop();
            _deviceRefreshDebounce.Start();
        });
    }

    private void OnSessionsChangedFromCoreAudio()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _sessionRefreshDebounce.Stop();
            _sessionRefreshDebounce.Start();
        });
    }

    private void OnRouteError(AudioInputRoute route, string message)
    {
        _dispatcher.BeginInvoke(() =>
        {
            ErrorBannerMessage = message;
            AppendLog(message);
            OnPropertyChanged(nameof(ActiveRouteCount));
            RelayCommand.RaiseCanExecuteChanged();
        });
    }

    private void OnFeedbackAutoMuted(AudioInputRoute route)
    {
        _dispatcher.BeginInvoke(() =>
        {
            string reason = route.StatusMessage ?? "feedback detected";
            ErrorBannerMessage = $"Feedback Guard muted '{route.InputDeviceName} → {route.OutputDeviceName}' ({reason})";
            AppendLog($"Feedback Guard tripped: {route.InputDeviceName} → {route.OutputDeviceName} ({reason})");
            OnPropertyChanged(nameof(ActiveRouteCount));
            RelayCommand.RaiseCanExecuteChanged();
        });
    }

    private void OnActivityLogged(string message)
    {
        _dispatcher.BeginInvoke(() => AppendLog(message));
    }

    private void AppendLog(string message)
    {
        DeviceActivityLog.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
        while (DeviceActivityLog.Count > 100)
            DeviceActivityLog.RemoveAt(DeviceActivityLog.Count - 1);
    }

    private void SaveConfig()
    {
        var config = new AppSettingsConfig
        {
            LatencyMs = _selectedLatencyMs,
            FeedbackGuardEnabled = _feedbackGuardEnabled,
            LastSelectedInputDeviceId = _selectedInputDevice?.Id,
            SavedInputRoutes = ActiveRoutes.Select(r => new SavedInputRoute
            {
                InputDeviceId = r.InputDeviceId,
                OutputDeviceId = r.OutputDeviceId,
                Volume = r.Volume,
                IsMuted = r.IsMuted
            }).ToList()
        };
        _persistenceService.Save(config);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _meterTimer.Stop();
        _sessionRefreshDebounce.Stop();
        _deviceRefreshDebounce.Stop();

        _deviceService.DevicesChanged -= OnDevicesChangedFromCoreAudio;
        _deviceService.ActivityLogged -= OnActivityLogged;
        _routingEngine.RouteError -= OnRouteError;
        _routingEngine.FeedbackAutoMuted -= OnFeedbackAutoMuted;
        _sessionService.SessionsChanged -= OnSessionsChangedFromCoreAudio;

        SaveConfig();
        _routingEngine.Dispose();
        _sessionService.Dispose();
        _deviceService.Dispose();
    }
}
