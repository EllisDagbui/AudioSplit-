using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using AudioSplit.Interop;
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
    private readonly EndpointVolumeService _endpointVolumeService;
    private readonly AudioInputRoutingEngine _routingEngine;
    private readonly OutputSplitterEngine _outputSplitterEngine;
    private readonly AudioSessionService _sessionService;
    private readonly RoutePersistenceService _persistenceService;
    private readonly BackgroundWorkQueue _workQueue = new();
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _sessionRefreshDebounce;
    private readonly DispatcherTimer _deviceRefreshDebounce;

    private ActiveSection _selectedSection = ActiveSection.OutputSplitter;
    private AudioDeviceInfo? _selectedInputDevice;
    private AudioDeviceInfo? _splitSourceDevice;
    private SplitSourceKind _splitSourceMode = SplitSourceKind.Device;
    private AudioSessionInfo? _selectedSplitApp;
    private string _newSplitGroupName = string.Empty;
    private string? _errorBannerMessage;
    private string? _infoBannerMessage;
    private int _selectedWiredLatencyMs = 30;
    private int _selectedBluetoothLatencyMs = 60;
    private Dictionary<string, DeviceLatencyProfile> _deviceLatencyProfiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _feedbackGuardEnabled = true;
    private bool _autoAlignOutputs = true;
    private float _masterVolume = 1.0f;
    private bool _masterMuted;
    private float _masterPeakLeft;
    private float _masterPeakRight;
    private bool _isSplitterMixerView;
    private bool _minimizeToTray = true;
    private string? _virtualHubDeviceId;
    private string? _previousDefaultOutputDeviceId;
    private AudioDeviceInfo? _detectedVirtualHubDevice;
    private bool _isBusy;
    private string? _busyText;
    private int _deviceMeterPollInFlight;
    private int _deviceRefreshQueued;
    private int _sessionRefreshQueued;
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

    public IReadOnlyList<int> LatencyOptions { get; } = new[] { 10, 20, 30, 40, 60, 80 };
    public IReadOnlyList<int> BluetoothLatencyOptions { get; } = new[] { 30, 40, 60, 80, 120, 160 };

    public event Action? TrayStateChanged;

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
                ScheduleSave();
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
                ScheduleSave();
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

    public float MasterVolume
    {
        get => _masterVolume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1.5f);
            if (SetProperty(ref _masterVolume, clamped))
            {
                _outputSplitterEngine.MasterVolume = clamped;
                ScheduleSave();
            }
        }
    }

    public bool MasterMuted
    {
        get => _masterMuted;
        set
        {
            if (SetProperty(ref _masterMuted, value))
            {
                _outputSplitterEngine.MasterMuted = value;
                ScheduleSave();
                TrayStateChanged?.Invoke();
            }
        }
    }

    public float MasterPeakLeft
    {
        get => _masterPeakLeft;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_masterPeakLeft - clamped) > 0.002f || (clamped == 0f && _masterPeakLeft != 0f))
            {
                _masterPeakLeft = clamped;
                OnPropertyChanged();
            }
        }
    }

    public float MasterPeakRight
    {
        get => _masterPeakRight;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_masterPeakRight - clamped) > 0.002f || (clamped == 0f && _masterPeakRight != 0f))
            {
                _masterPeakRight = clamped;
                OnPropertyChanged();
            }
        }
    }

    public bool IsSplitterCardView
    {
        get => !_isSplitterMixerView;
        set
        {
            if (value && _isSplitterMixerView)
            {
                _isSplitterMixerView = false;
                OnPropertyChanged(nameof(IsSplitterCardView));
                OnPropertyChanged(nameof(IsSplitterMixerView));
                ScheduleSave();
            }
        }
    }

    public bool IsSplitterMixerView
    {
        get => _isSplitterMixerView;
        set
        {
            if (value && !_isSplitterMixerView)
            {
                _isSplitterMixerView = true;
                OnPropertyChanged(nameof(IsSplitterCardView));
                OnPropertyChanged(nameof(IsSplitterMixerView));
                ScheduleSave();
            }
        }
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set
        {
            if (SetProperty(ref _minimizeToTray, value))
                ScheduleSave();
        }
    }

    public bool IsVirtualHubDetected => _detectedVirtualHubDevice is not null;
    public string VirtualHubName => _detectedVirtualHubDevice?.FriendlyName ?? "VB-Audio Virtual Cable not detected";
    public bool IsVirtualHubActive =>
        _detectedVirtualHubDevice is not null && _detectedVirtualHubDevice.IsDefaultConsole;
    public bool CanRestorePreviousDefault =>
        IsVirtualHubActive &&
        !string.IsNullOrWhiteSpace(_previousDefaultOutputDeviceId) &&
        OutputDevices.Any(d =>
            string.Equals(d.Id, _previousDefaultOutputDeviceId, StringComparison.OrdinalIgnoreCase) &&
            !d.IsVirtualCable);
    public string PreviousDefaultOutputName =>
        OutputDevices.FirstOrDefault(d =>
            string.Equals(d.Id, _previousDefaultOutputDeviceId, StringComparison.OrdinalIgnoreCase))?.FriendlyName
        ?? "Previous Speakers";

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public string? BusyText
    {
        get => _busyText;
        set => SetProperty(ref _busyText, value);
    }

    public int SelectedLatencyMs
    {
        get => _selectedWiredLatencyMs;
        set => SelectedWiredLatencyMs = value;
    }

    public int SelectedWiredLatencyMs
    {
        get => _selectedWiredLatencyMs;
        set
        {
            if (SetProperty(ref _selectedWiredLatencyMs, value))
            {
                OnPropertyChanged(nameof(SelectedLatencyMs));
                _routingEngine.TargetLatencyMs = value;
                _outputSplitterEngine.TargetLatencyMs = value;
                ScheduleSave();
                _workQueue.Enqueue(() =>
                {
                    _outputSplitterEngine.RestartActiveRoutesForTransport(isBluetooth: false, out string? err);
                    if (err is not null)
                        _dispatcher.BeginInvoke(() => ErrorBannerMessage = err);
                });
            }
        }
    }

    public int SelectedBluetoothLatencyMs
    {
        get => _selectedBluetoothLatencyMs;
        set
        {
            if (SetProperty(ref _selectedBluetoothLatencyMs, value))
            {
                _outputSplitterEngine.TargetBluetoothLatencyMs = value;
                ScheduleSave();
                _workQueue.Enqueue(() =>
                {
                    _outputSplitterEngine.RestartActiveRoutesForTransport(isBluetooth: true, out string? err);
                    if (err is not null)
                        _dispatcher.BeginInvoke(() => ErrorBannerMessage = err);
                });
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
                ScheduleSave();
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
                ScheduleSave();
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
    public ICommand ToggleSplitEqCommand { get; }
    public ICommand ResetSplitEqCommand { get; }
    public ICommand ToggleSplitLatencyCommand { get; }
    public ICommand ResetDeviceCalibrationCommand { get; }
    public ICommand OpenLagCalibratorCommand { get; }
    public ICommand ResyncSplitRoutesCommand { get; }
    public ICommand StopAllSplitRoutesCommand { get; }
    public ICommand ToggleMasterMuteCommand { get; }
    public ICommand EnableVirtualHubCommand { get; }
    public ICommand RestorePreviousDefaultCommand { get; }
    public ICommand SetDefaultDeviceCommand { get; }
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
        EndpointVolumeService endpointVolumeService,
        AudioInputRoutingEngine routingEngine,
        OutputSplitterEngine outputSplitterEngine,
        AudioSessionService sessionService,
        RoutePersistenceService persistenceService,
        Dispatcher dispatcher)
    {
        _deviceService = deviceService;
        _endpointVolumeService = endpointVolumeService;
        _routingEngine = routingEngine;
        _outputSplitterEngine = outputSplitterEngine;
        _sessionService = sessionService;
        _persistenceService = persistenceService;
        _dispatcher = dispatcher;

        // ~30 Hz lock-free meter cadence for crisp, fluid studio meters
        _meterTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _meterTimer.Tick += (_, _) => OnMeterTick();

        _sessionRefreshDebounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _sessionRefreshDebounce.Tick += (_, _) =>
        {
            _sessionRefreshDebounce.Stop();
            RefreshSessionsAsync();
        };

        _deviceRefreshDebounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _deviceRefreshDebounce.Tick += (_, _) =>
        {
            _deviceRefreshDebounce.Stop();
            RefreshDevicesAsync(alsoRefreshSessions: true);
        };

        AddAndStartSelectedRoutesCommand = new RelayCommand(AddAndStartSelectedRoutes, CanStartSelectedRoutes);
        ToggleRouteCommand = new RelayCommand(p => { if (p is AudioInputRoute r) ToggleRoute(r); });
        RemoveRouteCommand = new RelayCommand(p => { if (p is AudioInputRoute r) RemoveRoute(r); });
        StopAllRoutesCommand = new RelayCommand(StopAllRoutes, () => ActiveRoutes.Any(r => r.IsActive));
        AddAndStartSplitRoutesCommand = new RelayCommand(AddAndStartSplitRoutes, CanStartSplitRoutes);
        ToggleSplitRouteCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) ToggleSplitRoute(s); });
        RemoveSplitRouteCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) RemoveSplitRoute(s); });
        ToggleSplitEqCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) s.IsEqExpanded = !s.IsEqExpanded; });
        ResetSplitEqCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) s.ResetEqAndBalance(); });
        ToggleSplitLatencyCommand = new RelayCommand(p => { if (p is OutputSplitRoute s) s.IsLatencyExpanded = !s.IsLatencyExpanded; });
        ResetDeviceCalibrationCommand = new RelayCommand(p =>
        {
            if (p is OutputSplitRoute s)
                s.CalibratedDelayMs = 0;
            else if (p is AudioDeviceInfo d)
                ApplyCalibratedDeviceDelay(d.Id, 0);
        });
        OpenLagCalibratorCommand = new RelayCommand(OpenLagCalibrator);
        ResyncSplitRoutesCommand = new RelayCommand(ResyncSplitRoutes, () => OutputSplitRoutes.Any(s => s.IsActive));
        StopAllSplitRoutesCommand = new RelayCommand(StopAllSplitRoutes, () => OutputSplitRoutes.Any(s => s.IsActive));
        ToggleMasterMuteCommand = new RelayCommand(() => MasterMuted = !MasterMuted);
        EnableVirtualHubCommand = new RelayCommand(EnableVirtualHub, () => _detectedVirtualHubDevice is not null);
        RestorePreviousDefaultCommand = new RelayCommand(RestorePreviousDefault, () => CanRestorePreviousDefault);
        SetDefaultDeviceCommand = new RelayCommand(p => { if (p is AudioDeviceInfo d) SetDefaultOutputById(d.Id); });
        SaveSplitGroupCommand = new RelayCommand(SaveSplitGroup, CanSaveSplitGroup);
        LoadSplitGroupCommand = new RelayCommand(p => { if (p is OutputSplitGroup g) LoadSplitGroup(g, autoStart: false); });
        StartSplitGroupCommand = new RelayCommand(p => { if (p is OutputSplitGroup g) LoadSplitGroup(g, autoStart: true); });
        DeleteSplitGroupCommand = new RelayCommand(p => { if (p is OutputSplitGroup g) DeleteSplitGroup(g); });
        RefreshDevicesCommand = new RelayCommand(() => RefreshDevicesAsync(alsoRefreshSessions: true));
        RefreshSessionsCommand = new RelayCommand(RefreshSessionsAsync);
        ResetAppRouteCommand = new RelayCommand(p => { if (p is AudioSessionInfo s) ResetAppRoute(s); });
        ResetAllAppRoutesCommand = new RelayCommand(ResetAllAppRoutes);
        DismissErrorCommand = new RelayCommand(() => ErrorBannerMessage = null);
        DismissInfoCommand = new RelayCommand(() => InfoBannerMessage = null);
        ClearLogCommand = new RelayCommand(() => DeviceActivityLog.Clear());

        _deviceService.DevicesChanged += OnDevicesChangedFromCoreAudio;
        _deviceService.ActivityLogged += OnActivityLogged;
        _endpointVolumeService.EndpointVolumeChanged += OnEndpointVolumeChangedFromCoreAudio;
        _routingEngine.RouteError += OnRouteError;
        _routingEngine.FeedbackAutoMuted += OnFeedbackAutoMuted;
        _outputSplitterEngine.RouteError += OnSplitRouteError;
        _sessionService.SessionsChanged += OnSessionsChangedFromCoreAudio;
    }

    public void Initialize()
    {
        AppSettingsConfig config = _persistenceService.Load();
        int migratedWired = config.LatencyMs.HasValue && LatencyOptions.Contains(config.LatencyMs.Value)
            ? config.LatencyMs.Value
            : config.WiredLatencyMs;
        _selectedWiredLatencyMs = LatencyOptions.Contains(migratedWired) ? migratedWired : 30;
        _selectedBluetoothLatencyMs = BluetoothLatencyOptions.Contains(config.BluetoothLatencyMs)
            ? config.BluetoothLatencyMs
            : 60;
        _deviceLatencyProfiles = config.DeviceLatencyProfiles is not null
            ? new Dictionary<string, DeviceLatencyProfile>(config.DeviceLatencyProfiles, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DeviceLatencyProfile>(StringComparer.OrdinalIgnoreCase);

        _feedbackGuardEnabled = config.FeedbackGuardEnabled;
        _autoAlignOutputs = config.AutoAlignOutputs;
        _masterVolume = Math.Clamp(config.MasterVolume, 0f, 1.5f);
        _masterMuted = config.MasterMuted;
        _isSplitterMixerView = config.SplitterMixerView;
        _minimizeToTray = config.MinimizeToTray;
        _virtualHubDeviceId = config.VirtualHubDeviceId;
        _previousDefaultOutputDeviceId = config.PreviousDefaultOutputDeviceId;

        _routingEngine.TargetLatencyMs = _selectedWiredLatencyMs;
        _outputSplitterEngine.TargetLatencyMs = _selectedWiredLatencyMs;
        _outputSplitterEngine.TargetBluetoothLatencyMs = _selectedBluetoothLatencyMs;
        _outputSplitterEngine.AutoAlignEnabled = _autoAlignOutputs;
        _routingEngine.FeedbackGuardEnabled = _feedbackGuardEnabled;
        _outputSplitterEngine.MasterVolume = _masterVolume;
        _outputSplitterEngine.MasterMuted = _masterMuted;

        OnPropertyChanged(nameof(SelectedLatencyMs));
        OnPropertyChanged(nameof(SelectedWiredLatencyMs));
        OnPropertyChanged(nameof(SelectedBluetoothLatencyMs));
        OnPropertyChanged(nameof(FeedbackGuardEnabled));
        OnPropertyChanged(nameof(AutoAlignOutputs));
        OnPropertyChanged(nameof(MasterVolume));
        OnPropertyChanged(nameof(MasterMuted));
        OnPropertyChanged(nameof(IsSplitterCardView));
        OnPropertyChanged(nameof(IsSplitterMixerView));
        OnPropertyChanged(nameof(MinimizeToTray));

        SavedSplitGroups.Clear();
        foreach (OutputSplitGroup group in config.SavedOutputSplitGroups)
        {
            if (!string.IsNullOrWhiteSpace(group.Name))
                SavedSplitGroups.Add(group);
        }

        // Load devices, endpoint volumes, and sessions off the UI thread so startup renders immediately.
        SetBusy(true, "Scanning Windows audio devices...");
        _workQueue.Enqueue(() =>
        {
            var inputs = _deviceService.GetInputDevices();
            var outputs = _deviceService.GetOutputDevices();
            var allIds = inputs.Concat(outputs).Select(d => d.Id).ToList();
            var volumes = _endpointVolumeService.SyncEndpoints(allIds);
            var sessions = _sessionService.EnumerateSessions();

            _dispatcher.BeginInvoke(() =>
            {
                if (_isDisposed) return;

                ApplyDeviceSnapshot(inputs, outputs, volumes, config.LastSelectedInputDeviceId, config.LastSelectedSplitSourceDeviceId);
                ApplySessionSnapshot(sessions);

                foreach (SavedInputRoute saved in config.SavedInputRoutes)
                {
                    AudioDeviceInfo? input = InputDevices.FirstOrDefault(d =>
                        string.Equals(d.Id, saved.InputDeviceId, StringComparison.OrdinalIgnoreCase));
                    AudioDeviceInfo? output = OutputDevices.FirstOrDefault(d =>
                        string.Equals(d.Id, saved.OutputDeviceId, StringComparison.OrdinalIgnoreCase));
                    if (input is null || output is null) continue;
                    ActiveRoutes.Add(CreateRouteModel(input, output, saved.Volume, saved.IsMuted));
                }

                foreach (SavedOutputSplitRoute saved in config.SavedOutputSplitRoutes)
                {
                    OutputSplitRoute? split = MaterializeSplitRoute(saved);
                    if (split is not null)
                        OutputSplitRoutes.Add(split);
                }

                SyncAppSplitRouteProcessIds();
                SetBusy(false, null);
                AppendLog($"Audio engine ready · {InputDevices.Count} inputs, {OutputDevices.Count} outputs.");

                if (!_sessionService.IsPerAppRoutingSupported)
                    InfoBannerMessage = $"Per-app output redirection notice: {_sessionService.RoutingBackendInfo}";

                NotifyVirtualHubPropertiesChanged();
                TrayStateChanged?.Invoke();
                _meterTimer.Start();
            });
        });
    }

    public void ReportError(string message)
    {
        _dispatcher.BeginInvoke(() => ErrorBannerMessage = message);
    }

    public void ToggleMasterMute()
    {
        _dispatcher.BeginInvoke(() => MasterMuted = !MasterMuted);
    }

    public void StopAllSplitRoutesFromTray()
    {
        _dispatcher.BeginInvoke(StopAllSplitRoutes);
    }

    public void SetDefaultOutputById(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        ErrorBannerMessage = null;
        _workQueue.Enqueue(() =>
        {
            string? currentDefault = _deviceService.GetDefaultDeviceId(DataFlow.Render, Role.Console);
            bool ok = PolicyConfigClient.TrySetDefaultEndpoint(deviceId, out string? error, includeCommunications: true);

            _dispatcher.BeginInvoke(() =>
            {
                if (!ok)
                {
                    ErrorBannerMessage = error ?? "Failed to change Windows default output.";
                    return;
                }

                AudioDeviceInfo? target = OutputDevices.FirstOrDefault(d =>
                    string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));

                if (target is not null && target.IsVirtualCable &&
                    !string.IsNullOrWhiteSpace(currentDefault) &&
                    !string.Equals(currentDefault, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _previousDefaultOutputDeviceId = currentDefault;
                    _virtualHubDeviceId = deviceId;
                    ScheduleSave();
                }

                string name = target?.FriendlyName ?? deviceId;
                InfoBannerMessage = $"Windows default output set to '{name}'.";
                AppendLog($"Default output switched to '{name}'.");
                RefreshDevicesAsync(alsoRefreshSessions: false);
            });
        });
    }

    private void EnableVirtualHub()
    {
        AudioDeviceInfo? hub = _detectedVirtualHubDevice;
        if (hub is null) return;

        ErrorBannerMessage = null;
        SetBusy(true, $"Activating {hub.FriendlyName} as Hub...");
        _workQueue.Enqueue(() =>
        {
            string? prevDefault = _deviceService.GetDefaultDeviceId(DataFlow.Render, Role.Console);
            bool ok = PolicyConfigClient.TrySetDefaultEndpoint(hub.Id, out string? error, includeCommunications: true);

            _dispatcher.BeginInvoke(() =>
            {
                SetBusy(false, null);
                if (!ok)
                {
                    ErrorBannerMessage = error ?? "Could not switch Windows default output to VB-Cable.";
                    return;
                }

                if (!string.IsNullOrWhiteSpace(prevDefault) &&
                    !string.Equals(prevDefault, hub.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _previousDefaultOutputDeviceId = prevDefault;
                }

                _virtualHubDeviceId = hub.Id;
                IsSplitDeviceMode = true;
                SplitSourceDevice = hub;

                foreach (OutputSplitRoute route in OutputSplitRoutes)
                {
                    if (route.SourceKind == SplitSourceKind.Device)
                        route.IsVirtualHub = string.Equals(route.SourceDeviceId, hub.Id, StringComparison.OrdinalIgnoreCase);
                }

                // Automatically uncheck the hub as a target and suggest checking previous real speakers.
                if (!string.IsNullOrWhiteSpace(_previousDefaultOutputDeviceId))
                {
                    SplitTargetSelectionItem? prevTarget = SplitTargetsForNewRoute.FirstOrDefault(t =>
                        string.Equals(t.Device.Id, _previousDefaultOutputDeviceId, StringComparison.OrdinalIgnoreCase));
                    if (prevTarget is not null && !prevTarget.IsSourceDevice)
                        prevTarget.IsSelected = true;
                }

                ScheduleSave();
                NotifyVirtualHubPropertiesChanged();
                InfoBannerMessage = $"Virtual Hub active! Windows now plays into '{hub.FriendlyName}'. Pick your real speakers/headphones below and click Mirror & Start.";
                AppendLog($"Virtual Hub activated on '{hub.FriendlyName}'.");
                RefreshDevicesAsync(alsoRefreshSessions: false);
            });
        });
    }

    private void RestorePreviousDefault()
    {
        if (string.IsNullOrWhiteSpace(_previousDefaultOutputDeviceId))
            return;

        string restoreId = _previousDefaultOutputDeviceId;
        SetDefaultOutputById(restoreId);
    }

    private void RefreshDevicesAsync(bool alsoRefreshSessions)
    {
        if (_isDisposed) return;
        if (Interlocked.Exchange(ref _deviceRefreshQueued, 1) != 0)
            return;

        _workQueue.Enqueue(() =>
        {
            try
            {
                var inputs = _deviceService.GetInputDevices();
                var outputs = _deviceService.GetOutputDevices();
                var allIds = inputs.Concat(outputs).Select(d => d.Id).ToList();
                var volumes = _endpointVolumeService.SyncEndpoints(allIds);
                IReadOnlyList<AudioSessionInfo>? sessions = alsoRefreshSessions
                    ? _sessionService.EnumerateSessions()
                    : null;

                _dispatcher.BeginInvoke(() =>
                {
                    if (_isDisposed) return;
                    ApplyDeviceSnapshot(inputs, outputs, volumes, SelectedInputDevice?.Id, SplitSourceDevice?.Id);
                    if (sessions is not null)
                        ApplySessionSnapshot(sessions);
                    TrayStateChanged?.Invoke();
                });
            }
            finally
            {
                Interlocked.Exchange(ref _deviceRefreshQueued, 0);
            }
        });
    }

    private void RefreshSessionsAsync()
    {
        if (_isDisposed) return;
        if (Interlocked.Exchange(ref _sessionRefreshQueued, 1) != 0)
            return;

        _workQueue.Enqueue(() =>
        {
            try
            {
                var sessions = _sessionService.EnumerateSessions();
                _dispatcher.BeginInvoke(() =>
                {
                    if (_isDisposed) return;
                    ApplySessionSnapshot(sessions);
                });
            }
            finally
            {
                Interlocked.Exchange(ref _sessionRefreshQueued, 0);
            }
        });
    }

    /// <summary>
    /// Keyed in-place diffing prevents tearing down WPF visual trees, open ComboBoxes,
    /// or active slider focus whenever devices change or default endpoints switch.
    /// </summary>
    private void ApplyDeviceSnapshot(
        IReadOnlyList<AudioDeviceInfo> newInputs,
        IReadOnlyList<AudioDeviceInfo> newOutputs,
        Dictionary<string, (float Volume, bool Muted)> volumes,
        string? desiredInputId,
        string? desiredSplitSourceId)
    {
        DiffDeviceCollection(InputDevices, newInputs, volumes);
        DiffDeviceCollection(OutputDevices, newOutputs, volumes);

        // Diff OutputTargetsForNewRoute
        var outputTargetMap = OutputTargetsForNewRoute.ToDictionary(x => x.Device.Id, StringComparer.OrdinalIgnoreCase);
        var validOutputIds = OutputDevices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = OutputTargetsForNewRoute.Count - 1; i >= 0; i--)
        {
            if (!validOutputIds.Contains(OutputTargetsForNewRoute[i].Device.Id))
                OutputTargetsForNewRoute.RemoveAt(i);
        }
        foreach (AudioDeviceInfo dev in OutputDevices)
        {
            if (!outputTargetMap.ContainsKey(dev.Id))
                OutputTargetsForNewRoute.Add(new DeviceSelectionItem { Device = dev });
        }

        // Diff SplitTargetsForNewRoute
        var splitTargetMap = SplitTargetsForNewRoute.ToDictionary(x => x.Device.Id, StringComparer.OrdinalIgnoreCase);
        for (int i = SplitTargetsForNewRoute.Count - 1; i >= 0; i--)
        {
            if (!validOutputIds.Contains(SplitTargetsForNewRoute[i].Device.Id))
                SplitTargetsForNewRoute.RemoveAt(i);
        }
        foreach (AudioDeviceInfo dev in OutputDevices)
        {
            if (!splitTargetMap.ContainsKey(dev.Id))
                SplitTargetsForNewRoute.Add(new SplitTargetSelectionItem { Device = dev });
        }

        // Diff AppOutputOptions without resetting bound ComboBoxes unnecessarily
        foreach (AudioSessionInfo s in AudioSessions)
            s.OutputDeviceChangedByUser = null;
        try
        {
            if (AppOutputOptions.Count == 0 || AppOutputOptions[0].DeviceId is not null)
                AppOutputOptions.Insert(0, new OutputChoiceOption { DeviceId = null, DisplayName = "System Default" });

            for (int i = AppOutputOptions.Count - 1; i >= 1; i--)
            {
                string? id = AppOutputOptions[i].DeviceId;
                if (id is null || !validOutputIds.Contains(id))
                    AppOutputOptions.RemoveAt(i);
            }

            var existingOptionIds = AppOutputOptions
                .Where(o => o.DeviceId is not null)
                .Select(o => o.DeviceId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (AudioDeviceInfo dev in OutputDevices)
            {
                if (!existingOptionIds.Contains(dev.Id))
                    AppOutputOptions.Add(new OutputChoiceOption { DeviceId = dev.Id, DisplayName = dev.FriendlyName });
                else
                {
                    var match = AppOutputOptions.FirstOrDefault(o =>
                        o.DeviceId is not null && string.Equals(o.DeviceId, dev.Id, StringComparison.OrdinalIgnoreCase));
                    if (match is not null && match.DisplayName != dev.FriendlyName)
                        match.DisplayName = dev.FriendlyName;
                }
            }
        }
        finally
        {
            foreach (AudioSessionInfo s in AudioSessions)
                s.OutputDeviceChangedByUser = OnAppOutputDeviceChanged;
        }

        _selectedInputDevice = !string.IsNullOrWhiteSpace(desiredInputId)
            ? InputDevices.FirstOrDefault(d => string.Equals(d.Id, desiredInputId, StringComparison.OrdinalIgnoreCase))
              ?? InputDevices.FirstOrDefault(d => d.IsDefaultConsole)
              ?? InputDevices.FirstOrDefault()
            : InputDevices.FirstOrDefault(d => d.IsDefaultConsole) ?? InputDevices.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedInputDevice));

        _splitSourceDevice = !string.IsNullOrWhiteSpace(desiredSplitSourceId)
            ? OutputDevices.FirstOrDefault(d => string.Equals(d.Id, desiredSplitSourceId, StringComparison.OrdinalIgnoreCase))
              ?? OutputDevices.FirstOrDefault(d => d.IsDefaultConsole)
              ?? OutputDevices.FirstOrDefault()
            : OutputDevices.FirstOrDefault(d => d.IsDefaultConsole) ?? OutputDevices.FirstOrDefault();
        OnPropertyChanged(nameof(SplitSourceDevice));

        // Prefer primary "CABLE Input" endpoint if present, otherwise any VB-Cable render endpoint.
        _detectedVirtualHubDevice =
            OutputDevices.FirstOrDefault(d => d.FriendlyName.Contains("cable input", StringComparison.OrdinalIgnoreCase))
            ?? OutputDevices.FirstOrDefault(d => d.IsVirtualCable);

        foreach (OutputSplitRoute route in OutputSplitRoutes)
        {
            if (route.SourceKind == SplitSourceKind.Device)
                route.IsVirtualHub = _detectedVirtualHubDevice is not null &&
                    string.Equals(route.SourceDeviceId, _detectedVirtualHubDevice.Id, StringComparison.OrdinalIgnoreCase);
        }

        NotifyVirtualHubPropertiesChanged();
        UpdateFeedbackPairFlags();
        UpdateSplitTargetFlags();
        OnPropertyChanged(nameof(ActiveRouteCount));
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void DiffDeviceCollection(
        ObservableCollection<AudioDeviceInfo> target,
        IReadOnlyList<AudioDeviceInfo> incoming,
        Dictionary<string, (float Volume, bool Muted)> volumes)
    {
        var incomingById = incoming.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!incomingById.ContainsKey(target[i].Id))
            {
                target[i].EndpointVolumeChangedByUser = null;
                target.RemoveAt(i);
            }
        }

        var existingById = target.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        foreach (AudioDeviceInfo src in incoming)
        {
            if (existingById.TryGetValue(src.Id, out AudioDeviceInfo? existing))
            {
                existing.FriendlyName = src.FriendlyName;
                existing.EnumeratorName = src.EnumeratorName;
                existing.TransportKind = src.TransportKind;
                existing.IsDefaultConsole = src.IsDefaultConsole;
                existing.IsDefaultCommunications = src.IsDefaultCommunications;
                existing.SampleRate = src.SampleRate;
                existing.Channels = src.Channels;
                if (_deviceLatencyProfiles.TryGetValue(src.Id, out var prof))
                    existing.CalibratedDelayMs = prof.CalibratedDelayMs;
                if (volumes.TryGetValue(src.Id, out var v))
                    existing.SetEndpointStateSilent(v.Volume, v.Muted);
            }
            else
            {
                if (_deviceLatencyProfiles.TryGetValue(src.Id, out var prof))
                    src.CalibratedDelayMs = prof.CalibratedDelayMs;
                if (volumes.TryGetValue(src.Id, out var v))
                    src.SetEndpointStateSilent(v.Volume, v.Muted);
                src.EndpointVolumeChangedByUser = OnDeviceEndpointVolumeChangedByUser;
                target.Add(src);
            }
        }
    }

    private void ApplySessionSnapshot(IReadOnlyList<AudioSessionInfo> sessions)
    {
        uint? prevSelectedPid = SelectedSplitApp?.ProcessId;

        var incomingKeys = new HashSet<string>(sessions.Select(SessionKey), StringComparer.OrdinalIgnoreCase);
        for (int i = AudioSessions.Count - 1; i >= 0; i--)
        {
            if (!incomingKeys.Contains(SessionKey(AudioSessions[i])))
            {
                AudioSessions[i].OutputDeviceChangedByUser = null;
                AudioSessions.RemoveAt(i);
            }
        }

        var existingByKey = AudioSessions.ToDictionary(SessionKey, StringComparer.OrdinalIgnoreCase);
        foreach (AudioSessionInfo s in sessions)
        {
            string key = SessionKey(s);
            if (!existingByKey.ContainsKey(key))
            {
                s.OutputDeviceChangedByUser = OnAppOutputDeviceChanged;
                AudioSessions.Add(s);
            }
        }

        // Keep deduplicated mirrorable apps list up to date
        var desiredApps = new Dictionary<uint, AudioSessionInfo>();
        foreach (AudioSessionInfo s in AudioSessions)
        {
            if (s.ProcessId == 0 || s.IsSystemSounds) continue;
            desiredApps.TryAdd(s.ProcessId, s);
        }

        for (int i = MirrorableApps.Count - 1; i >= 0; i--)
        {
            if (!desiredApps.ContainsKey(MirrorableApps[i].ProcessId))
                MirrorableApps.RemoveAt(i);
        }

        var existingAppPids = MirrorableApps.Select(a => a.ProcessId).ToHashSet();
        foreach (var (pid, app) in desiredApps)
        {
            if (!existingAppPids.Contains(pid))
                MirrorableApps.Add(app);
        }

        SelectedSplitApp = prevSelectedPid.HasValue
            ? MirrorableApps.FirstOrDefault(a => a.ProcessId == prevSelectedPid.Value) ?? MirrorableApps.FirstOrDefault()
            : MirrorableApps.FirstOrDefault();

        SyncAppSplitRouteProcessIds();
        OnPropertyChanged(nameof(PlayingAppCount));
    }

    private static string SessionKey(AudioSessionInfo s) => $"{s.ProcessId}:{s.DisplayName}";

    private void OnDeviceEndpointVolumeChangedByUser(AudioDeviceInfo device)
    {
        string id = device.Id;
        float vol = device.EndpointVolume;
        bool muted = device.EndpointMuted;
        _workQueue.Enqueue(() => _endpointVolumeService.TrySetVolumeAndMute(id, vol, muted));
    }

    private void OnEndpointVolumeChangedFromCoreAudio(string deviceId, float volume, bool muted)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed) return;
            AudioDeviceInfo? dev = OutputDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))
                ?? InputDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            dev?.SetEndpointStateSilent(volume, muted);
        });
    }

    private void NotifyVirtualHubPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsVirtualHubDetected));
        OnPropertyChanged(nameof(VirtualHubName));
        OnPropertyChanged(nameof(IsVirtualHubActive));
        OnPropertyChanged(nameof(CanRestorePreviousDefault));
        OnPropertyChanged(nameof(PreviousDefaultOutputName));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void UpdateFeedbackPairFlags()
    {
        AudioDeviceInfo? input = SelectedInputDevice;
        foreach (DeviceSelectionItem item in OutputTargetsForNewRoute)
            item.IsPotentialFeedbackPair = input is not null && AudioMath.IsLikelyFeedbackPair(input, item.Device);
    }

    private bool CanStartSelectedRoutes()
        => SelectedInputDevice is not null && OutputTargetsForNewRoute.Any(x => x.IsSelected);

    private void AddAndStartSelectedRoutes()
    {
        if (SelectedInputDevice is null) return;
        List<DeviceSelectionItem> targets = OutputTargetsForNewRoute.Where(x => x.IsSelected).ToList();
        if (targets.Count == 0) return;

        ErrorBannerMessage = null;
        AudioDeviceInfo input = SelectedInputDevice;
        var toStart = new List<AudioInputRoute>();

        foreach (DeviceSelectionItem target in targets)
        {
            AudioInputRoute? existing = ActiveRoutes.FirstOrDefault(r =>
                string.Equals(r.InputDeviceId, input.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.OutputDeviceId, target.Device.Id, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                if (!existing.IsActive)
                    toStart.Add(existing);
                continue;
            }

            AudioInputRoute route = CreateRouteModel(input, target.Device, 1.0f, false);
            route.IsFeedbackWarning = target.IsPotentialFeedbackPair;
            route.StatusMessage = "Starting...";
            ActiveRoutes.Add(route);
            toStart.Add(route);
        }

        ScheduleSave();
        if (toStart.Count == 0) return;

        _workQueue.Enqueue(() =>
        {
            int started = 0;
            string? lastErr = null;
            foreach (AudioInputRoute r in toStart)
            {
                if (_routingEngine.StartRoute(r, out string? err))
                    started++;
                else if (err is not null)
                    lastErr = err;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (lastErr is not null) ErrorBannerMessage = lastErr;
                if (started > 0) AppendLog($"Started {started} route(s) from '{input.FriendlyName}'.");
                OnPropertyChanged(nameof(ActiveRouteCount));
                RelayCommand.RaiseCanExecuteChanged();
            });
        });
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
                ScheduleSave();
            }
        };
    }

    private void ToggleRoute(AudioInputRoute route)
    {
        ErrorBannerMessage = null;
        if (route.IsActive)
        {
            route.StatusMessage = "Stopping...";
            _workQueue.Enqueue(() =>
            {
                _routingEngine.StopRoute(route);
                _dispatcher.BeginInvoke(() =>
                {
                    AppendLog($"Stopped route: {route.InputDeviceName} → {route.OutputDeviceName}");
                    OnPropertyChanged(nameof(ActiveRouteCount));
                    RelayCommand.RaiseCanExecuteChanged();
                });
            });
        }
        else
        {
            if (route.Status == RouteStatus.FeedbackBlocked)
                route.IsMuted = false;

            route.StatusMessage = "Starting...";
            _workQueue.Enqueue(() =>
            {
                bool ok = _routingEngine.StartRoute(route, out string? err);
                _dispatcher.BeginInvoke(() =>
                {
                    if (ok) AppendLog($"Started route: {route.InputDeviceName} → {route.OutputDeviceName}");
                    else if (err is not null) ErrorBannerMessage = err;
                    OnPropertyChanged(nameof(ActiveRouteCount));
                    RelayCommand.RaiseCanExecuteChanged();
                });
            });
        }
    }

    private void RemoveRoute(AudioInputRoute route)
    {
        ActiveRoutes.Remove(route);
        ScheduleSave();
        OnPropertyChanged(nameof(ActiveRouteCount));
        RelayCommand.RaiseCanExecuteChanged();

        _workQueue.Enqueue(() =>
        {
            _routingEngine.StopRoute(route);
            _dispatcher.BeginInvoke(() =>
                AppendLog($"Removed route: {route.InputDeviceName} → {route.OutputDeviceName}"));
        });
    }

    private void StopAllRoutes()
    {
        _workQueue.Enqueue(() =>
        {
            _routingEngine.StopAll();
            _dispatcher.BeginInvoke(() =>
            {
                AppendLog("Stopped all active input routes.");
                OnPropertyChanged(nameof(ActiveRouteCount));
                RelayCommand.RaiseCanExecuteChanged();
            });
        });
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
        if (targets.Count == 0) return;

        ErrorBannerMessage = null;
        var toStart = new List<OutputSplitRoute>();
        string sourceLabel;

        if (_splitSourceMode == SplitSourceKind.Device)
        {
            if (SplitSourceDevice is null) return;
            AudioDeviceInfo src = SplitSourceDevice;
            sourceLabel = src.FriendlyName;
            bool isHub = _detectedVirtualHubDevice is not null &&
                string.Equals(src.Id, _detectedVirtualHubDevice.Id, StringComparison.OrdinalIgnoreCase);

            foreach (SplitTargetSelectionItem target in targets)
            {
                OutputSplitRoute? existing = OutputSplitRoutes.FirstOrDefault(r =>
                    r.SourceKind == SplitSourceKind.Device &&
                    string.Equals(r.SourceDeviceId, src.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.TargetDeviceId, target.Device.Id, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    existing.IsVirtualHub = isHub;
                    if (!existing.IsActive)
                        toStart.Add(existing);
                    continue;
                }

                OutputSplitRoute split = CreateSplitRouteModel(
                    SplitSourceKind.Device, src.Id, src.FriendlyName, 0, string.Empty, null,
                    target.Device, 1.0f, false, 0, 0f, 0f, 0f, 0f, isHub);
                split.StatusMessage = "Starting...";
                OutputSplitRoutes.Add(split);
                toStart.Add(split);
            }
        }
        else
        {
            if (SelectedSplitApp is null) return;
            if (!IsAppMirroringSupported)
            {
                ErrorBannerMessage = "Mirroring an individual app requires Windows 10 Build 20348+ or Windows 11.";
                return;
            }

            AudioSessionInfo app = SelectedSplitApp;
            sourceLabel = app.DisplayName;

            foreach (SplitTargetSelectionItem target in targets)
            {
                OutputSplitRoute? existing = OutputSplitRoutes.FirstOrDefault(r =>
                    r.SourceKind == SplitSourceKind.App &&
                    MatchesAppIdentity(r, app) &&
                    string.Equals(r.TargetDeviceId, target.Device.Id, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    existing.SourceProcessId = app.ProcessId;
                    if (!existing.IsActive)
                        toStart.Add(existing);
                    continue;
                }

                OutputSplitRoute split = CreateSplitRouteModel(
                    SplitSourceKind.App, app.CurrentOutputDeviceId, app.DisplayName,
                    app.ProcessId, app.ProcessName, app.ExecutablePath,
                    target.Device, 1.0f, false, 0, 0f, 0f, 0f, 0f, false);
                split.StatusMessage = "Starting...";
                OutputSplitRoutes.Add(split);
                toStart.Add(split);
            }
        }

        ScheduleSave();
        if (toStart.Count == 0) return;

        _workQueue.Enqueue(() =>
        {
            int started = 0;
            string? lastErr = null;
            foreach (OutputSplitRoute r in toStart)
            {
                if (_outputSplitterEngine.StartRoute(r, out string? err))
                    started++;
                else if (err is not null)
                    lastErr = err;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (lastErr is not null) ErrorBannerMessage = lastErr;
                if (started > 0) AppendLog($"Started mirroring '{sourceLabel}' to {started} output(s).");
                OnPropertyChanged(nameof(ActiveSplitCount));
                RelayCommand.RaiseCanExecuteChanged();
                TrayStateChanged?.Invoke();
            });
        });
    }

    private OutputSplitRoute? MaterializeSplitRoute(SavedOutputSplitRoute saved)
    {
        AudioDeviceInfo? target = OutputDevices.FirstOrDefault(d =>
            string.Equals(d.Id, saved.TargetDeviceId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return null;

        if (saved.SourceKind == SplitSourceKind.Device)
        {
            AudioDeviceInfo? source = OutputDevices.FirstOrDefault(d =>
                string.Equals(d.Id, saved.SourceDeviceId, StringComparison.OrdinalIgnoreCase));
            if (source is null || string.Equals(source.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                return null;

            bool isHub = _detectedVirtualHubDevice is not null &&
                string.Equals(source.Id, _detectedVirtualHubDevice.Id, StringComparison.OrdinalIgnoreCase);

            return CreateSplitRouteModel(
                SplitSourceKind.Device, source.Id, source.FriendlyName, 0, string.Empty, null,
                target, saved.Volume, saved.IsMuted, saved.DelayMs,
                saved.BassDb, saved.MidDb, saved.TrebleDb, saved.Balance, isHub);
        }

        AudioSessionInfo? liveApp = FindLiveSessionForSavedApp(saved.SourceExecutablePath, saved.SourceProcessName);
        OutputSplitRoute route = CreateSplitRouteModel(
            SplitSourceKind.App,
            liveApp?.CurrentOutputDeviceId ?? saved.SourceDeviceId,
            string.IsNullOrWhiteSpace(saved.SourceDisplayName) ? (liveApp?.DisplayName ?? saved.SourceProcessName) : saved.SourceDisplayName,
            liveApp?.ProcessId ?? 0, saved.SourceProcessName, saved.SourceExecutablePath,
            target, saved.Volume, saved.IsMuted, saved.DelayMs,
            saved.BassDb, saved.MidDb, saved.TrebleDb, saved.Balance, false);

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
        int delayMs,
        float bassDb,
        float midDb,
        float trebleDb,
        float balance,
        bool isVirtualHub)
    {
        var route = new OutputSplitRoute
        {
            SourceKind = sourceKind,
            SourceDeviceId = sourceDeviceId,
            SourceDeviceName = sourceDisplayName,
            SourceProcessId = processId,
            SourceProcessName = processName,
            SourceExecutablePath = executablePath,
            TargetDeviceId = target.Id,
            TargetDeviceName = target.FriendlyName,
            TransportKind = target.TransportKind,
            Volume = volume,
            IsMuted = muted,
            DelayMs = delayMs,
            BassDb = bassDb,
            MidDb = midDb,
            TrebleDb = trebleDb,
            Balance = balance,
            IsVirtualHub = isVirtualHub,
            Status = RouteStatus.Stopped,
            StatusMessage = "Ready",
            SettingsChanged = r =>
            {
                _outputSplitterEngine.UpdateRouteSettings(r);
                ScheduleSave();
            }
        };

        if (_deviceLatencyProfiles.TryGetValue(target.Id, out DeviceLatencyProfile? profile))
            route.SetLatencyProfileSilent(profile.CustomBufferMs, profile.UseExclusiveMode, profile.CalibratedDelayMs);

        route.LatencyProfileChanged = OnSplitLatencyProfileChanged;
        return route;
    }

    private void OnSplitLatencyProfileChanged(OutputSplitRoute route, bool requiresRestart)
    {
        UpsertDeviceProfile(route.TargetDeviceId, route.CustomBufferMs, route.UseExclusiveMode, route.CalibratedDelayMs);

        // Keep sibling routes targeting the exact same physical endpoint in sync.
        foreach (OutputSplitRoute other in OutputSplitRoutes)
        {
            if (!ReferenceEquals(other, route) &&
                string.Equals(other.TargetDeviceId, route.TargetDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                other.SetLatencyProfileSilent(route.CustomBufferMs, route.UseExclusiveMode, route.CalibratedDelayMs);
            }
        }

        AudioDeviceInfo? dev = OutputDevices.FirstOrDefault(d =>
            string.Equals(d.Id, route.TargetDeviceId, StringComparison.OrdinalIgnoreCase));
        if (dev is not null)
            dev.CalibratedDelayMs = route.CalibratedDelayMs;

        ScheduleSave();

        if (requiresRestart)
        {
            _workQueue.Enqueue(() =>
            {
                if (!_outputSplitterEngine.RestartRouteIfActive(route, out string? err) && err is not null)
                    _dispatcher.BeginInvoke(() => ErrorBannerMessage = err);
            });
        }
        else
        {
            _outputSplitterEngine.RecalculateAutoAlign();
        }
    }

    private void UpsertDeviceProfile(string deviceId, int? customBufferMs, bool useExclusiveMode, int calibratedDelayMs)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var profile = new DeviceLatencyProfile
        {
            CustomBufferMs = customBufferMs,
            UseExclusiveMode = useExclusiveMode,
            CalibratedDelayMs = Math.Clamp(calibratedDelayMs, 0, 400)
        };

        if (profile.IsDefault)
            _deviceLatencyProfiles.Remove(deviceId);
        else
            _deviceLatencyProfiles[deviceId] = profile;
    }

    public void ApplyCalibratedDeviceDelay(string targetDeviceId, int measuredDelayMs)
    {
        int clamped = Math.Clamp(measuredDelayMs, 0, 400);
        _deviceLatencyProfiles.TryGetValue(targetDeviceId, out DeviceLatencyProfile? existing);
        int? customBuf = existing?.CustomBufferMs;
        bool useExcl = existing?.UseExclusiveMode ?? false;

        UpsertDeviceProfile(targetDeviceId, customBuf, useExcl, clamped);

        AudioDeviceInfo? dev = OutputDevices.FirstOrDefault(d =>
            string.Equals(d.Id, targetDeviceId, StringComparison.OrdinalIgnoreCase));
        if (dev is not null)
            dev.CalibratedDelayMs = clamped;

        foreach (OutputSplitRoute route in OutputSplitRoutes)
        {
            if (string.Equals(route.TargetDeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                route.SetLatencyProfileSilent(route.CustomBufferMs, route.UseExclusiveMode, clamped);
        }

        _outputSplitterEngine.RecalculateAutoAlign();
        ScheduleSave();

        string label = dev?.FriendlyName ?? targetDeviceId;
        InfoBannerMessage = clamped > 0
            ? $"Saved {clamped} ms calibrated lag for '{label}'. Auto-align updated across active splits."
            : $"Cleared calibrated lag for '{label}'.";
        AppendLog($"Calibrated wireless lag for '{label}': {clamped} ms.");
    }

    private void OpenLagCalibrator(object? parameter)
    {
        string? preselectId = parameter switch
        {
            OutputSplitRoute r => r.TargetDeviceId,
            AudioDeviceInfo d => d.Id,
            _ => OutputSplitRoutes.FirstOrDefault(r => r.IsBluetooth)?.TargetDeviceId
        };

        var vm = new LagCalibratorViewModel(
            _deviceService,
            OutputDevices,
            InputDevices,
            preselectId,
            ApplyCalibratedDeviceDelay,
            _dispatcher);

        var win = new Views.LagCalibratorWindow(vm)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        win.ShowDialog();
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
            if (byPath is not null) return byPath;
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
            split.StatusMessage = "Stopping...";
            _workQueue.Enqueue(() =>
            {
                _outputSplitterEngine.StopRoute(split);
                _dispatcher.BeginInvoke(() =>
                {
                    AppendLog($"Stopped output split: {split.SourceDeviceName} → {split.TargetDeviceName}");
                    OnPropertyChanged(nameof(ActiveSplitCount));
                    RelayCommand.RaiseCanExecuteChanged();
                    TrayStateChanged?.Invoke();
                });
            });
        }
        else
        {
            if (split.SourceKind == SplitSourceKind.App)
            {
                AudioSessionInfo? live = FindLiveSessionForSavedApp(split.SourceExecutablePath, split.SourceProcessName);
                if (live is not null)
                    split.SourceProcessId = live.ProcessId;
            }

            split.StatusMessage = "Starting...";
            _workQueue.Enqueue(() =>
            {
                bool ok = _outputSplitterEngine.StartRoute(split, out string? err);
                _dispatcher.BeginInvoke(() =>
                {
                    if (ok) AppendLog($"Started output split: {split.SourceDeviceName} → {split.TargetDeviceName}");
                    else if (err is not null) ErrorBannerMessage = err;
                    OnPropertyChanged(nameof(ActiveSplitCount));
                    RelayCommand.RaiseCanExecuteChanged();
                    TrayStateChanged?.Invoke();
                });
            });
        }
    }

    private void RemoveSplitRoute(OutputSplitRoute split)
    {
        OutputSplitRoutes.Remove(split);
        ScheduleSave();
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();

        _workQueue.Enqueue(() =>
        {
            _outputSplitterEngine.StopRoute(split);
            _dispatcher.BeginInvoke(() =>
            {
                AppendLog($"Removed output split: {split.SourceDeviceName} → {split.TargetDeviceName}");
                TrayStateChanged?.Invoke();
            });
        });
    }

    private void ResyncSplitRoutes()
    {
        _workQueue.Enqueue(() =>
        {
            _outputSplitterEngine.ResyncAll();
            _dispatcher.BeginInvoke(() =>
            {
                InfoBannerMessage = "Re-synced all active outputs onto the live frame edge.";
                AppendLog("Re-synced all active output split buffers.");
            });
        });
    }

    private void StopAllSplitRoutes()
    {
        _workQueue.Enqueue(() =>
        {
            _outputSplitterEngine.StopAll();
            _dispatcher.BeginInvoke(() =>
            {
                MasterPeakLeft = 0f;
                MasterPeakRight = 0f;
                AppendLog("Stopped all active output splits.");
                OnPropertyChanged(nameof(ActiveSplitCount));
                RelayCommand.RaiseCanExecuteChanged();
                TrayStateChanged?.Invoke();
            });
        });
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

        SavedSplitGroups.Add(new OutputSplitGroup { Name = name, Routes = snapshot });

        NewSplitGroupName = string.Empty;
        InfoBannerMessage = $"Saved split group '{name}' ({snapshot.Count} output{(snapshot.Count == 1 ? "" : "s")}).";
        AppendLog($"Saved split group '{name}' ({snapshot.Count} output(s)).");
        ScheduleSave();
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void LoadSplitGroup(OutputSplitGroup group, bool autoStart)
    {
        ErrorBannerMessage = null;
        var routesToAdd = new List<OutputSplitRoute>();
        int skipped = 0;

        foreach (SavedOutputSplitRoute saved in group.Routes)
        {
            OutputSplitRoute? route = MaterializeSplitRoute(saved);
            if (route is null) { skipped++; continue; }
            routesToAdd.Add(route);
        }

        OutputSplitRoutes.Clear();
        foreach (OutputSplitRoute r in routesToAdd)
            OutputSplitRoutes.Add(r);

        ScheduleSave();
        OnPropertyChanged(nameof(ActiveSplitCount));
        RelayCommand.RaiseCanExecuteChanged();

        _workQueue.Enqueue(() =>
        {
            _outputSplitterEngine.StopAll();
            int started = 0;
            string? lastErr = null;
            if (autoStart)
            {
                foreach (OutputSplitRoute r in routesToAdd)
                {
                    if (_outputSplitterEngine.StartRoute(r, out string? err))
                        started++;
                    else if (err is not null)
                        lastErr = err;
                }
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (lastErr is not null) ErrorBannerMessage = lastErr;
                AppendLog(autoStart
                    ? $"Started split group '{group.Name}': {started} active{(skipped > 0 ? $", {skipped} skipped" : "")}."
                    : $"Loaded split group '{group.Name}' ({routesToAdd.Count} route(s)).");
                OnPropertyChanged(nameof(ActiveSplitCount));
                RelayCommand.RaiseCanExecuteChanged();
                TrayStateChanged?.Invoke();
            });
        });
    }

    private void DeleteSplitGroup(OutputSplitGroup group)
    {
        SavedSplitGroups.Remove(group);
        AppendLog($"Deleted split group '{group.Name}'.");
        ScheduleSave();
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
        DelayMs = s.DelayMs,
        BassDb = s.BassDb,
        MidDb = s.MidDb,
        TrebleDb = s.TrebleDb,
        Balance = s.Balance
    };

    private void OnAppOutputDeviceChanged(AudioSessionInfo session, string? targetOutputDeviceId)
    {
        ErrorBannerMessage = null;
        _workQueue.Enqueue(() =>
        {
            bool ok = _sessionService.TryRedirectApplication(session, targetOutputDeviceId, out string? error);
            _dispatcher.BeginInvoke(() =>
            {
                if (!ok)
                {
                    ErrorBannerMessage = $"Failed to reroute '{session.DisplayName}': {error}";
                    session.SetAssignedOutputSilent(null);
                    return;
                }

                string destName = string.IsNullOrWhiteSpace(targetOutputDeviceId)
                    ? "System Default"
                    : OutputDevices.FirstOrDefault(d => string.Equals(d.Id, targetOutputDeviceId, StringComparison.OrdinalIgnoreCase))?.FriendlyName
                      ?? targetOutputDeviceId;

                InfoBannerMessage = $"Routed '{session.DisplayName}' → {destName}.";
                AppendLog($"App route set: {session.DisplayName} (PID {session.ProcessId}) → {destName}");

                _sessionRefreshDebounce.Stop();
                _sessionRefreshDebounce.Start();
            });
        });
    }

    private void ResetAppRoute(AudioSessionInfo session)
    {
        session.AssignedOutputDeviceId = null;
    }

    private void ResetAllAppRoutes()
    {
        ErrorBannerMessage = null;
        _workQueue.Enqueue(() =>
        {
            bool ok = _sessionService.TryResetAllApplicationRoutes(out string? err);
            _dispatcher.BeginInvoke(() =>
            {
                if (!ok)
                {
                    ErrorBannerMessage = $"Failed to reset app routes: {err}";
                    return;
                }

                InfoBannerMessage = "All application audio routes reset to Windows default.";
                AppendLog("Cleared all persisted per-application audio routes.");
                RefreshSessionsAsync();
            });
        });
    }

    private void OnMeterTick()
    {
        // Lock-free snapshots for Input Routing and Output Splitter (zero contention, silky ~30 Hz).
        _routingEngine.PollPeakMeters();
        var masterSnap = _outputSplitterEngine.PollPeakMeters();
        MasterPeakLeft = masterSnap.MasterLeft;
        MasterPeakRight = masterSnap.MasterRight;

        if (IsAppRoutingSelected)
        {
            _sessionService.PollSessionPeaks(AudioSessions);
            OnPropertyChanged(nameof(PlayingAppCount));
        }

        // Poll live Windows endpoint stereo meters off the UI thread strictly while Devices tab is visible.
        if (IsDevicesSelected && Interlocked.Exchange(ref _deviceMeterPollInFlight, 1) == 0)
        {
            Task.Run(() =>
            {
                try
                {
                    var peaks = _endpointVolumeService.ReadStereoPeaks();
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (_isDisposed) return;
                        foreach (AudioDeviceInfo dev in OutputDevices)
                        {
                            if (peaks.TryGetValue(dev.Id, out var p))
                            {
                                dev.PeakLeft = p.Left >= dev.PeakLeft ? p.Left : dev.PeakLeft * 0.78f;
                                dev.PeakRight = p.Right >= dev.PeakRight ? p.Right : dev.PeakRight * 0.78f;
                            }
                        }
                        foreach (AudioDeviceInfo dev in InputDevices)
                        {
                            if (peaks.TryGetValue(dev.Id, out var p))
                            {
                                dev.PeakLeft = p.Left >= dev.PeakLeft ? p.Left : dev.PeakLeft * 0.78f;
                                dev.PeakRight = p.Right >= dev.PeakRight ? p.Right : dev.PeakRight * 0.78f;
                            }
                        }
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _deviceMeterPollInFlight, 0);
                }
            });
        }
    }

    private void SetBusy(bool busy, string? text)
    {
        IsBusy = busy;
        BusyText = text;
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
            TrayStateChanged?.Invoke();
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

    private AppSettingsConfig BuildConfigSnapshot() => new()
    {
        LatencyMs = null,
        WiredLatencyMs = _selectedWiredLatencyMs,
        BluetoothLatencyMs = _selectedBluetoothLatencyMs,
        DeviceLatencyProfiles = new Dictionary<string, DeviceLatencyProfile>(_deviceLatencyProfiles, StringComparer.OrdinalIgnoreCase),
        FeedbackGuardEnabled = _feedbackGuardEnabled,
        AutoAlignOutputs = _autoAlignOutputs,
        MasterVolume = _masterVolume,
        MasterMuted = _masterMuted,
        SplitterMixerView = _isSplitterMixerView,
        MinimizeToTray = _minimizeToTray,
        VirtualHubDeviceId = _virtualHubDeviceId,
        PreviousDefaultOutputDeviceId = _previousDefaultOutputDeviceId,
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

    private void ScheduleSave()
    {
        if (_isDisposed) return;
        _persistenceService.ScheduleSave(BuildConfigSnapshot());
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
        _endpointVolumeService.EndpointVolumeChanged -= OnEndpointVolumeChangedFromCoreAudio;
        _routingEngine.RouteError -= OnRouteError;
        _routingEngine.FeedbackAutoMuted -= OnFeedbackAutoMuted;
        _outputSplitterEngine.RouteError -= OnSplitRouteError;
        _sessionService.SessionsChanged -= OnSessionsChangedFromCoreAudio;

        _persistenceService.Save(BuildConfigSnapshot());
        _persistenceService.Dispose();
        _workQueue.Dispose();
        _routingEngine.Dispose();
        _outputSplitterEngine.Dispose();
        _sessionService.Dispose();
        _endpointVolumeService.Dispose();
        _deviceService.Dispose();
    }
}
