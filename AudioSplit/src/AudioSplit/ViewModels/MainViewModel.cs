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
    OutputSplitter,
    AppRouting,
    Devices
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AudioDeviceService _deviceService;
    private readonly AudioInputRoutingEngine _routingEngine;
    private readonly OutputSplitterEngine _outputSplitterEngine;
    private readonly AudioSessionService _sessionService;
    private readonly RoutePersistenceService _persistenceService;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _sessionRefreshDebounce;
    private readonly DispatcherTimer _deviceRefreshDebounce;

    private ActiveSection _selectedSection = ActiveSection.InputRouting;
    private AudioDeviceInfo? _selectedInputDevice;
    private AudioDeviceInfo? _splitSourceDevice;
    private SplitSourceKind _splitSourceMode = SplitSourceKind.Device;
    private AudioSessionInfo? _selectedSplitApp;
    private string _newSplitGroupName = string.Empty;
    private string? _errorBannerMessage;
    private string? _infoBannerMessage;
    private int _selectedLatencyMs = 20;
    private bool _feedbackGuardEnabled = true;
    private bool _autoAlignOutputs = true;
    private bool _isDisposed;

    public ObservableCollection<AudioDeviceInfo> InputDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = new();
    public ObservableCollection<DeviceSelectionItem> OutputTargetsForNewRoute { get; } = new();
    public ObservableCollection<AudioInputRoute> ActiveRoutes { get; } = new();
    public ObservableCollection<SplitTargetSelectionItem> SplitTargetsForNewRoute { get; } = new();
    public ObservableCollection<OutputSplitRoute> OutputSplitRoutes { get; } = new();
    public ObservableCollection<OutputSplitGroup> SavedSplitGroups { get; } = new();
    public ObservableCollection<AudioSessionInfo> MirrorableApps { get; } = new();
    public ObservableCollection<AudioSessionInfo> AudioSessions { get; } = new();
    public ObservableCollection<OutputChoiceOption> AppOutputOptions { get; } = new();
    public ObservableCollection<string> DeviceActivityLog { get; } = new();

    public IReadOnlyList<int> LatencyOptions { get; } = new[] { 5, 10, 15, 20, 30, 40, 60, 80, 120 };

    public bool IsInputRoutingSelected
    {
        get => _selectedSection == ActiveSection.InputRouting;
        set { if (value) SelectedSection = ActiveSection.InputRouting; }
    }

    public bool IsOutputSplitterSelected
    {
        get => _selectedSection == ActiveSection.OutputSplitter;
        set { if (value) SelectedSection = ActiveSection.OutputSplitter; }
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
                OnPropertyChanged(nameof(IsOutputSplitterSelected));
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

    public AudioDeviceInfo? SplitSourceDevice
    {
        get => _splitSourceDevice;
        set
        {
            if (SetProperty(ref _splitSourceDevice, value))
            {
                UpdateSplitTargetFlags();
                SaveConfig();
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsSplitDeviceMode
    {
        get => _splitSourceMode == SplitSourceKind.Device;
        set
        {
            if (value && SetProperty(ref _splitSourceMode, SplitSourceKind.Device))
            {
                OnPropertyChanged(nameof(IsSplitDeviceMode));
                OnPropertyChanged(nameof(IsSplitAppMode));
                UpdateSplitTargetFlags();
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsSplitAppMode
    {
        get => _splitSourceMode == SplitSourceKind.App;
        set
        {
            if (value && SetProperty(ref _splitSourceMode, SplitSourceKind.App))
            {
                OnPropertyChanged(nameof(IsSplitDeviceMode));
                OnPropertyChanged(nameof(IsSplitAppMode));
                UpdateSplitTargetFlags();
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AudioSessionInfo? SelectedSplitApp
    {
        get => _selectedSplitApp;
        set
        {
            if (SetProperty(ref _selectedSplitApp, value))
            {
                UpdateSplitTargetFlags();
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string NewSplitGroupName
    {
        get => _newSplitGroupName;
        set
        {
            if (SetProperty(ref _newSplitGroupName, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsAppMirroringSupported => OutputSplitterEngine.IsAppMirroringSupported;

    public int SelectedLatencyMs
    {
        get => _selectedLatencyMs;
        set
        {
            if (SetProperty(ref _selectedLatencyMs, value))
            {
                _routingEngine.TargetLatencyMs = value;
                _outputSplitterEngine.TargetLatencyMs = value;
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

    public bool AutoAlignOutputs
    {
        get => _autoAlignOutputs;
        set
        {
            if (SetProperty(ref _autoAlignOutputs, value))
            {
                _outputSplitterEngine.AutoAlignEnabled = value;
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
    public int ActiveSplitCount => OutputSplitRoutes.Count(r => r.Status == RouteStatus.Active);
    public int PlayingAppCount => AudioSessions.Count(s => s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive);
    public string PerAppBackendLabel => _sessionService.RoutingBackendInfo;
    public bool IsPerAppRoutingSupported => _sessionService.IsPerAppRoutingSupported;

    public ICommand AddAndStartSelectedRoutesCommand { get; }
    public ICommand ToggleRouteCommand { get; }
    public ICommand RemoveRouteCommand { get; }
    public ICommand StopAllRoutesCommand { get; }
    public ICommand AddAndStartSplitRoutesCommand { get; }
    public ICommand ToggleSplitRouteCommand { get; }
    public ICommand RemoveSplitRouteCommand { get; }
    public ICommand ResyncSplitRoutesCommand { get; }
    public ICommand StopAllSplitRoutesCommand { get; }
    public ICommand SaveSplitGroupCommand { get; }
    public ICommand LoadSplitGroupCommand { get; }
    public ICommand StartSplitGroupCommand { get; }
    public ICommand DeleteSplitGroupCommand { get; }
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
        OutputSplitterEngine outputSplitterEngine,
        AudioSessionService sessionService,
        RoutePersistenceService persistenceService,
        Dispatcher dispatcher)
    {
        _deviceService = deviceService;
        _routingEngine = routingEngine;
        _outputSplitterEngine = outputSplitterEngine;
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
        AddAndStartSplitRoutesCommand = new RelayCommand(AddAndStartSplitRoutes, CanStartSplitRoutes);
        ToggleSplitRouteCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) ToggleSplitRoute(s); });
        RemoveSplitRouteCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) RemoveSplitRoute(s); });
        ResyncSplitRoutesCommand = new RelayCommand(ResyncSplitRoutes, () => OutputSplitRoutes.Any(s => s.IsActive));
        StopAllSplitRoutesCommand = new RelayCommand(StopAllSplitRoutes, () => OutputSplitRoutes.Any(s => s.IsActive));
        SaveSplitGroupCommand = new RelayCommand(SaveSplitGroup, CanSaveSplitGroup);
        LoadSplitGroupCommand = new RelayCommand(p => { if (p is OutputSplitGroup g) LoadSplitGroup(g, autoStart: false); });
        StartSplitGroupCommand = new RelayCommand(p => { if (p is OutputSplitGroup g) LoadSplitGroup(g, autoStart: true); });
        DeleteSplitGroupCommand = new RelayCommand(p => { if (p is OutputSplitGroup g) DeleteSplitGroup(g); });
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
        _outputSplitterEngine.RouteError += OnSplitRouteError;
        _sessionService.SessionsChanged += OnSessionsChangedFromCoreAudio;
    }

    public void Initialize()
    {
        AppSettingsConfig config = _persistenceService.Load();
        _selectedLatencyMs = LatencyOptions.Contains(config.LatencyMs) ? config.LatencyMs : 20;
        _feedbackGuardEnabled = config.FeedbackGuardEnabled;
        _autoAlignOutputs = config.AutoAlignOutputs;
        _routingEngine.TargetLatencyMs = _selectedLatencyMs;
        _outputSplitterEngine.TargetLatencyMs = _selectedLatencyMs;
        _outputSplitterEngine.AutoAlignEnabled = _autoAlignOutputs;
        _routingEngine.FeedbackGuardEnabled = _feedbackGuardEnabled;
        OnPropertyChanged(nameof(SelectedLatencyMs));
        OnPropertyChanged(nameof(FeedbackGuardEnabled));
        OnPropertyChanged(nameof(AutoAlignOutputs));

        RefreshDevices();

        if (!string.IsNullOrWhiteSpace(config.LastSelectedInputDeviceId))
        {
            AudioDeviceInfo? restored = InputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, config.LastSelectedInputDeviceId, StringComparison.OrdinalIgnoreCase));
            if (restored is not null)
                SelectedInputDevice = restored;
        }

        if (!string.IsNullOrWhiteSpace(config.LastSelectedSplitSourceDeviceId))
        {
            AudioDeviceInfo? restoredSource = OutputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, config.LastSelectedSplitSourceDeviceId, StringComparison.OrdinalIgnoreCase));
            if (restoredSource is not null)
                SplitSourceDevice = restoredSource;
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

        // Restore previously saved output split routes in Stopped state.
        foreach (SavedOutputSplitRoute saved in config.SavedOutputSplitRoutes)
        {
            OutputSplitRoute? split = MaterializeSplitRoute(saved);
            if (split is not null)
                OutputSplitRoutes.Add(split);
        }

        // Restore named split groups.
        SavedSplitGroups.Clear();
        foreach (OutputSplitGroup group in config.SavedOutputSplitGroups)
        {
            if (!string.IsNullOrWhiteSpace(group.Name))
                SavedSplitGroups.Add(group);
        }

        RefreshSessions();
        SyncAppSplitRouteProcessIds();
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
        string? prevSplitSourceId = SplitSourceDevice?.Id;
        var prevCheckedOutputIds = OutputTargetsForNewRoute
            .Where(x => x.IsSelected)
            .Select(x => x.Device.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prevCheckedSplitTargetIds = SplitTargetsForNewRoute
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
        SplitTargetsForNewRoute.Clear();
        foreach (AudioDeviceInfo dev in outputs)
        {
            OutputTargetsForNewRoute.Add(new DeviceSelectionItem
            {
                Device = dev,
                IsSelected = prevCheckedOutputIds.Contains(dev.Id)
            });

            SplitTargetsForNewRoute.Add(new SplitTargetSelectionItem
            {
                Device = dev,
                IsSelected = prevCheckedSplitTargetIds.Contains(dev.Id)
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

        if (prevSplitSourceId is not null)
        {
            SplitSourceDevice = OutputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, prevSplitSourceId, StringComparison.OrdinalIgnoreCase))
                ?? OutputDevices.FirstOrDefault(d => d.IsDefaultConsole)
                ?? OutputDevices.FirstOrDefault();
        }
        else
        {
            SplitSourceDevice = OutputDevices.FirstOrDefault(d => d.IsDefaultConsole)
                ?? OutputDevices.FirstOrDefault();
        }

        UpdateFeedbackPairFlags();
        UpdateSplitTargetFlags();
        OnPropertyChanged(nameof(ActiveRouteCount));
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void RefreshSessions()
    {
        uint? prevSelectedPid = SelectedSplitApp?.ProcessId;
        IReadOnlyList<AudioSessionInfo> sessions = _sessionService.EnumerateSessions();

        AudioSessions.Clear();
        foreach (AudioSessionInfo session in sessions)
        {
            session.OutputDeviceChangedByUser = OnAppOutputDeviceChanged;
            AudioSessions.Add(session);
        }

        // Build deduplicated list of mirrorable running apps (excluding system sounds / PID 0).
        MirrorableApps.Clear();
        var seenPids = new HashSet<uint>();
        foreach (AudioSessionInfo session in sessions)
        {
            if (session.ProcessId == 0 || session.IsSystemSounds)
                continue;
            if (seenPids.Add(session.ProcessId))
                MirrorableApps.Add(session);
        }

        if (prevSelectedPid.HasValue)
        {
            SelectedSplitApp = MirrorableApps.FirstOrDefault(a => a.ProcessId == prevSelectedPid.Value)
                ?? MirrorableApps.FirstOrDefault();
        }
        else
        {
            SelectedSplitApp = MirrorableApps.FirstOrDefault();
        }

        SyncAppSplitRouteProcessIds();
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

    private void UpdateSplitTargetFlags()
    {
        string? excludeId = _splitSourceMode == SplitSourceKind.Device
            ? SplitSourceDevice?.Id
            : SelectedSplitApp?.CurrentOutputDeviceId;

        foreach (SplitTargetSelectionItem item in SplitTargetsForNewRoute)
        {
            item.IsSourceDevice = !string.IsNullOrWhiteSpace(excludeId) &&
                string.Equals(item.Device.Id, excludeId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private bool CanStartSplitRoutes()
    {
        bool hasSource = _splitSourceMode == SplitSourceKind.Device
            ? SplitSourceDevice is not null
            : SelectedSplitApp is not null && IsAppMirroringSupported;
        return hasSource && SplitTargetsForNewRoute.Any(x => x.IsSelected && !x.IsSourceDevice);
    }

    private void AddAndStartSplitRoutes()
    {
        List<SplitTargetSelectionItem> targets = SplitTargetsForNewRoute
            .Where(x => x.IsSelected && !x.IsSourceDevice)
            .ToList();
        if (targets.Count == 0)
            return;

        ErrorBannerMessage = null;
        int startedCount = 0;

        if (_splitSourceMode == SplitSourceKind.Device)
        {
            if (SplitSourceDevice is null)
                return;

            foreach (SplitTargetSelectionItem target in targets)
            {
                OutputSplitRoute? existing = OutputSplitRoutes.FirstOrDefault(r =>
                    r.SourceKind == SplitSourceKind.Device &&
                    string.Equals(r.SourceDeviceId, SplitSourceDevice.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.TargetDeviceId, target.Device.Id, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    if (!existing.IsActive)
                    {
                        if (_outputSplitterEngine.StartRoute(existing, out string? restartErr))
                            startedCount++;
                        else if (restartErr is not null)
                            ErrorBannerMessage = restartErr;
                    }
                    continue;
                }

                OutputSplitRoute split = CreateSplitRouteModel(
                    SplitSourceKind.Device,
                    SplitSourceDevice.Id,
                    SplitSourceDevice.FriendlyName,
                    processId: 0,
                    processName: string.Empty,
                    executablePath: null,
                    target.Device,
                    volume: 1.0f,
                    muted: false,
                    delayMs: 0);
                OutputSplitRoutes.Add(split);

                if (_outputSplitterEngine.StartRoute(split, out string? err))
                    startedCount++;
                else if (err is not null)
                    ErrorBannerMessage = err;
            }

            if (startedCount > 0)
                AppendLog($"Started mirroring '{SplitSourceDevice.FriendlyName}' to {startedCount} extra output(s).");
        }
        else
        {
            if (SelectedSplitApp is null)
                return;

            if (!IsAppMirroringSupported)
            {
                ErrorBannerMessage = "Mirroring an individual app requires Windows 10 Build 20348+ or Windows 11.";
                return;
            }

            foreach (SplitTargetSelectionItem target in targets)
            {
                OutputSplitRoute? existing = OutputSplitRoutes.FirstOrDefault(r =>
                    r.SourceKind == SplitSourceKind.App &&
                    MatchesAppIdentity(r, SelectedSplitApp) &&
                    string.Equals(r.TargetDeviceId, target.Device.Id, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    existing.SourceProcessId = SelectedSplitApp.ProcessId;
                    if (!existing.IsActive)
                    {
                        if (_outputSplitterEngine.StartRoute(existing, out string? restartErr))
                            startedCount++;
                        else if (restartErr is not null)
                            ErrorBannerMessage = restartErr;
                    }
                    continue;
                }

                OutputSplitRoute split = CreateSplitRouteModel(
                    SplitSourceKind.App,
                    SelectedSplitApp.CurrentOutputDeviceId,
                    SelectedSplitApp.DisplayName,
                    SelectedSplitApp.ProcessId,
                    SelectedSplitApp.ProcessName,
                    SelectedSplitApp.ExecutablePath,
                    target.Device,
                    volume: 1.0f,
                    muted: false,
                    delayMs: 0);
                OutputSplitRoutes.Add(split);

                if (_outputSplitterEngine.StartRoute(split, out string? err))
                    startedCount++;
                else if (err is not null)
                    ErrorBannerMessage = err;
            }

            if (startedCount > 0)
                AppendLog($"Started mirroring app '{SelectedSplitApp.DisplayName}' to {startedCount} extra output(s).");
        }

        SaveConfig();
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private OutputSplitRoute? MaterializeSplitRoute(SavedOutputSplitRoute saved)
    {
        AudioDeviceInfo? target = OutputDevices.FirstOrDefault(d =>
            string.Equals(d.Id, saved.TargetDeviceId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return null;

        if (saved.SourceKind == SplitSourceKind.Device)
        {
            AudioDeviceInfo? source = OutputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, saved.SourceDeviceId, StringComparison.OrdinalIgnoreCase));
            if (source is null || string.Equals(source.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                return null;

            return CreateSplitRouteModel(
                SplitSourceKind.Device,
                source.Id,
                source.FriendlyName,
                processId: 0,
                processName: string.Empty,
                executablePath: null,
                target,
                saved.Volume,
                saved.IsMuted,
                saved.DelayMs);
        }

        AudioSessionInfo? liveApp = FindLiveSessionForSavedApp(saved.SourceExecutablePath, saved.SourceProcessName);
        OutputSplitRoute route = CreateSplitRouteModel(
            SplitSourceKind.App,
            liveApp?.CurrentOutputDeviceId ?? saved.SourceDeviceId,
            string.IsNullOrWhiteSpace(saved.SourceDisplayName) ? (liveApp?.DisplayName ?? saved.SourceProcessName) : saved.SourceDisplayName,
            liveApp?.ProcessId ?? 0,
            saved.SourceProcessName,
            saved.SourceExecutablePath,
            target,
            saved.Volume,
            saved.IsMuted,
            saved.DelayMs);

        if (liveApp is null)
            route.StatusMessage = "App not running — open it and click Start";

        return route;
    }

    private OutputSplitRoute CreateSplitRouteModel(
        SplitSourceKind sourceKind,
        string sourceDeviceId,
        string sourceDisplayName,
        uint processId,
        string processName,
        string? executablePath,
        AudioDeviceInfo target,
        float volume,
        bool muted,
        int delayMs)
    {
        return new OutputSplitRoute
        {
            SourceKind = sourceKind,
            SourceDeviceId = sourceDeviceId,
            SourceDeviceName = sourceDisplayName,
            SourceProcessId = processId,
            SourceProcessName = processName,
            SourceExecutablePath = executablePath,
            TargetDeviceId = target.Id,
            TargetDeviceName = target.FriendlyName,
            Volume = volume,
            IsMuted = muted,
            DelayMs = delayMs,
            Status = RouteStatus.Stopped,
            StatusMessage = "Ready",
            SettingsChanged = r =>
            {
                _outputSplitterEngine.UpdateRouteSettings(r);
                SaveConfig();
            }
        };
    }

    private void SyncAppSplitRouteProcessIds()
    {
        foreach (OutputSplitRoute route in OutputSplitRoutes)
        {
            if (route.SourceKind != SplitSourceKind.App || route.IsActive)
                continue;

            AudioSessionInfo? live = FindLiveSessionForSavedApp(route.SourceExecutablePath, route.SourceProcessName);
            if (live is not null)
            {
                route.SourceProcessId = live.ProcessId;
                if (route.Status == RouteStatus.Stopped &&
                    route.StatusMessage?.StartsWith("App not running", StringComparison.OrdinalIgnoreCase) == true)
                {
                    route.StatusMessage = "Ready";
                }
            }
            else if (route.SourceProcessId != 0)
            {
                route.SourceProcessId = 0;
                route.StatusMessage = "App not running — open it and click Start";
            }
        }
    }

    private AudioSessionInfo? FindLiveSessionForSavedApp(string? exePath, string processName)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            AudioSessionInfo? byPath = MirrorableApps.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(s.ExecutablePath) &&
                string.Equals(s.ExecutablePath, exePath, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null)
                return byPath;
        }

        if (!string.IsNullOrWhiteSpace(processName))
        {
            return MirrorableApps.FirstOrDefault(s =>
                string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private static bool MatchesAppIdentity(OutputSplitRoute route, AudioSessionInfo session)
    {
        if (!string.IsNullOrWhiteSpace(route.SourceExecutablePath) &&
            !string.IsNullOrWhiteSpace(session.ExecutablePath))
        {
            return string.Equals(route.SourceExecutablePath, session.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(route.SourceProcessName) &&
               string.Equals(route.SourceProcessName, session.ProcessName, StringComparison.OrdinalIgnoreCase);
    }

    private void ToggleSplitRoute(OutputSplitRoute split)
    {
        ErrorBannerMessage = null;
        if (split.IsActive)
        {
            _outputSplitterEngine.StopRoute(split);
            AppendLog($"Stopped output split: {split.SourceDeviceName} → {split.TargetDeviceName}");
        }
        else
        {
            if (split.SourceKind == SplitSourceKind.App)
            {
                AudioSessionInfo? live = FindLiveSessionForSavedApp(split.SourceExecutablePath, split.SourceProcessName);
                if (live is not null)
                    split.SourceProcessId = live.ProcessId;
            }

            if (_outputSplitterEngine.StartRoute(split, out string? err))
                AppendLog($"Started output split: {split.SourceDeviceName} → {split.TargetDeviceName}");
            else if (err is not null)
                ErrorBannerMessage = err;
        }

        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void RemoveSplitRoute(OutputSplitRoute split)
    {
        _outputSplitterEngine.StopRoute(split);
        OutputSplitRoutes.Remove(split);
        AppendLog($"Removed output split: {split.SourceDeviceName} → {split.TargetDeviceName}");
        SaveConfig();
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void ResyncSplitRoutes()
    {
        _outputSplitterEngine.ResyncAll();
        InfoBannerMessage = "Re-synced all active outputs onto the live frame edge.";
        AppendLog("Re-synced all active output split buffers.");
    }

    private void StopAllSplitRoutes()
    {
        _outputSplitterEngine.StopAll();
        AppendLog("Stopped all active output splits.");
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private bool CanSaveSplitGroup()
        => !string.IsNullOrWhiteSpace(NewSplitGroupName) && OutputSplitRoutes.Count > 0;

    private void SaveSplitGroup()
    {
        string name = NewSplitGroupName.Trim();
        if (string.IsNullOrEmpty(name) || OutputSplitRoutes.Count == 0)
            return;

        var snapshot = OutputSplitRoutes.Select(ToSavedSplitRoute).ToList();
        OutputSplitGroup? existing = SavedSplitGroups.FirstOrDefault(g =>
            string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
            SavedSplitGroups.Remove(existing);

        SavedSplitGroups.Add(new OutputSplitGroup
        {
            Name = name,
            Routes = snapshot
        });

        NewSplitGroupName = string.Empty;
        InfoBannerMessage = $"Saved split group '{name}' ({snapshot.Count} output{(snapshot.Count == 1 ? "" : "s")}).";
        AppendLog($"Saved split group '{name}' ({snapshot.Count} output(s)).");
        SaveConfig();
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void LoadSplitGroup(OutputSplitGroup group, bool autoStart)
    {
        ErrorBannerMessage = null;
        _outputSplitterEngine.StopAll();
        OutputSplitRoutes.Clear();

        int started = 0;
        int skipped = 0;

        foreach (SavedOutputSplitRoute saved in group.Routes)
        {
            OutputSplitRoute? route = MaterializeSplitRoute(saved);
            if (route is null)
            {
                skipped++;
                continue;
            }

            OutputSplitRoutes.Add(route);
            if (autoStart)
            {
                if (_outputSplitterEngine.StartRoute(route, out string? err))
                    started++;
                else if (err is not null)
                    ErrorBannerMessage = err;
            }
        }

        if (autoStart)
            AppendLog($"Started split group '{group.Name}': {started} active{(skipped > 0 ? $", {skipped} skipped" : "")}.");
        else
            AppendLog($"Loaded split group '{group.Name}' ({OutputSplitRoutes.Count} route(s)).");

        SaveConfig();
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void DeleteSplitGroup(OutputSplitGroup group)
    {
        SavedSplitGroups.Remove(group);
        AppendLog($"Deleted split group '{group.Name}'.");
        SaveConfig();
    }

    private static SavedOutputSplitRoute ToSavedSplitRoute(OutputSplitRoute s) => new()
    {
        SourceKind = s.SourceKind,
        SourceDeviceId = s.SourceDeviceId,
        SourceDisplayName = s.SourceDeviceName,
        SourceProcessName = s.SourceProcessName,
        SourceExecutablePath = s.SourceExecutablePath,
        TargetDeviceId = s.TargetDeviceId,
        TargetDeviceName = s.TargetDeviceName,
        Volume = s.Volume,
        IsMuted = s.IsMuted,
        DelayMs = s.DelayMs
    };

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
        _outputSplitterEngine.PollPeakMeters();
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

    private void OnSplitRouteError(OutputSplitRoute route, string message)
    {
        _dispatcher.BeginInvoke(() =>
        {
            ErrorBannerMessage = message;
            AppendLog(message);
            OnPropertyChanged(nameof(ActiveSplitCount));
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
            AutoAlignOutputs = _autoAlignOutputs,
            LastSelectedInputDeviceId = _selectedInputDevice?.Id,
            SavedInputRoutes = ActiveRoutes.Select(r => new SavedInputRoute
            {
                InputDeviceId = r.InputDeviceId,
                OutputDeviceId = r.OutputDeviceId,
                Volume = r.Volume,
                IsMuted = r.IsMuted
            }).ToList(),
            LastSelectedSplitSourceDeviceId = _splitSourceDevice?.Id,
            SavedOutputSplitRoutes = OutputSplitRoutes.Select(ToSavedSplitRoute).ToList(),
            SavedOutputSplitGroups = SavedSplitGroups.ToList()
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
        _outputSplitterEngine.RouteError -= OnSplitRouteError;
        _sessionService.SessionsChanged -= OnSessionsChangedFromCoreAudio;

        SaveConfig();
        _routingEngine.Dispose();
        _outputSplitterEngine.Dispose();
        _sessionService.Dispose();
        _deviceService.Dispose();
    }
}
