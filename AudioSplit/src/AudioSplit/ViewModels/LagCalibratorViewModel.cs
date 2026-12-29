using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;
using AudioSplit.Models;
using AudioSplit.Services;

namespace AudioSplit.ViewModels;

public sealed class LagCalibratorViewModel : ObservableObject, IDisposable
{
    private readonly BluetoothLagCalibratorService _calibrator;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string, int> _applyCallback;
    private readonly List<int> _tapSamples = new();

    private AudioDeviceInfo? _selectedReferenceDevice;
    private AudioDeviceInfo? _selectedTargetDevice;
    private AudioDeviceInfo? _selectedMicDevice;
    private int _offsetMs;
    private bool _isBeatPlaying;
    private bool _isBeatFlashing;
    private bool _isMeasuring;
    private string _statusMessage = "Pick your wired Reference output and Bluetooth Target output, then test with Beat Sync or Auto Chirp.";
    private string _confidenceLabel = string.Empty;
    private bool _hasMeasurement;
    private bool _isManualTabSelected = true;
    private CancellationTokenSource? _chirpCts;
    private DispatcherTimer? _flashResetTimer;
    private bool _disposed;

    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; }
    public ObservableCollection<AudioDeviceInfo> InputDevices { get; }

    public AudioDeviceInfo? SelectedReferenceDevice
    {
        get => _selectedReferenceDevice;
        set
        {
            if (SetProperty(ref _selectedReferenceDevice, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public AudioDeviceInfo? SelectedTargetDevice
    {
        get => _selectedTargetDevice;
        set
        {
            if (SetProperty(ref _selectedTargetDevice, value))
            {
                if (value is not null && value.CalibratedDelayMs > 0 && _offsetMs == 0)
                    OffsetMs = value.CalibratedDelayMs;
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AudioDeviceInfo? SelectedMicDevice
    {
        get => _selectedMicDevice;
        set
        {
            if (SetProperty(ref _selectedMicDevice, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public int OffsetMs
    {
        get => _offsetMs;
        set
        {
            int clamped = Math.Clamp(value, 0, 400);
            if (SetProperty(ref _offsetMs, clamped))
            {
                _calibrator.PreviewOffsetMs = clamped;
                OnPropertyChanged(nameof(OffsetLabel));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string OffsetLabel => $"{_offsetMs} ms";

    public bool IsManualTabSelected
    {
        get => _isManualTabSelected;
        set
        {
            if (SetProperty(ref _isManualTabSelected, value))
                OnPropertyChanged(nameof(IsAutoTabSelected));
        }
    }

    public bool IsAutoTabSelected
    {
        get => !_isManualTabSelected;
        set
        {
            if (value == _isManualTabSelected)
            {
                _isManualTabSelected = !value;
                OnPropertyChanged(nameof(IsManualTabSelected));
                OnPropertyChanged(nameof(IsAutoTabSelected));
                if (value && IsBeatPlaying)
                    StopBeatSync();
            }
        }
    }

    public bool IsBeatPlaying
    {
        get => _isBeatPlaying;
        set
        {
            if (SetProperty(ref _isBeatPlaying, value))
            {
                OnPropertyChanged(nameof(BeatButtonLabel));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string BeatButtonLabel => _isBeatPlaying ? "Stop Beat Test" : "Start Beat Test";

    public bool IsBeatFlashing
    {
        get => _isBeatFlashing;
        set => SetProperty(ref _isBeatFlashing, value);
    }

    public bool IsMeasuring
    {
        get => _isMeasuring;
        set
        {
            if (SetProperty(ref _isMeasuring, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string ConfidenceLabel
    {
        get => _confidenceLabel;
        set => SetProperty(ref _confidenceLabel, value);
    }

    public bool HasMeasurement
    {
        get => _hasMeasurement;
        set => SetProperty(ref _hasMeasurement, value);
    }

    public ICommand ToggleBeatSyncCommand { get; }
    public ICommand TapBeatCommand { get; }
    public ICommand NudgeOffsetCommand { get; }
    public ICommand ClearTapsCommand { get; }
    public ICommand RunChirpMeasureCommand { get; }
    public ICommand ApplyOffsetCommand { get; }

    public event Action? RequestClose;

    public LagCalibratorViewModel(
        AudioDeviceService deviceService,
        IEnumerable<AudioDeviceInfo> outputs,
        IEnumerable<AudioDeviceInfo> inputs,
        string? preselectedTargetDeviceId,
        Action<string, int> applyCallback,
        Dispatcher dispatcher)
    {
        _calibrator = new BluetoothLagCalibratorService(deviceService);
        _dispatcher = dispatcher;
        _applyCallback = applyCallback;

        OutputDevices = new ObservableCollection<AudioDeviceInfo>(
            outputs.Where(d => d.TransportKind != DeviceTransportKind.VirtualHub));
        InputDevices = new ObservableCollection<AudioDeviceInfo>(inputs);

        // Preselect target (explicitly requested, else first Bluetooth device, else second output)
        _selectedTargetDevice = !string.IsNullOrWhiteSpace(preselectedTargetDeviceId)
            ? OutputDevices.FirstOrDefault(d => string.Equals(d.Id, preselectedTargetDeviceId, StringComparison.OrdinalIgnoreCase))
            : null;
        _selectedTargetDevice ??= OutputDevices.FirstOrDefault(d => d.IsBluetooth)
            ?? OutputDevices.Skip(1).FirstOrDefault()
            ?? OutputDevices.FirstOrDefault();

        // Preselect a non-Bluetooth wired reference output if available
        _selectedReferenceDevice = OutputDevices.FirstOrDefault(d =>
            !d.IsBluetooth && (_selectedTargetDevice is null || !string.Equals(d.Id, _selectedTargetDevice.Id, StringComparison.OrdinalIgnoreCase)))
            ?? OutputDevices.FirstOrDefault(d =>
                _selectedTargetDevice is null || !string.Equals(d.Id, _selectedTargetDevice.Id, StringComparison.OrdinalIgnoreCase))
            ?? OutputDevices.FirstOrDefault();

        _selectedMicDevice = InputDevices.FirstOrDefault(d => d.IsDefaultConsole) ?? InputDevices.FirstOrDefault();

        if (_selectedTargetDevice is not null && _selectedTargetDevice.CalibratedDelayMs > 0)
            _offsetMs = _selectedTargetDevice.CalibratedDelayMs;

        _flashResetTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _flashResetTimer.Tick += (_, _) =>
        {
            _flashResetTimer.Stop();
            IsBeatFlashing = false;
        };

        _calibrator.BeatPulsed += OnBeatPulsed;

        ToggleBeatSyncCommand = new RelayCommand(ToggleBeatSync, CanRunTest);
        TapBeatCommand = new RelayCommand(RecordTap, () => IsBeatPlaying);
        NudgeOffsetCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int delta))
                OffsetMs += delta;
        });
        ClearTapsCommand = new RelayCommand(() =>
        {
            _tapSamples.Clear();
            OffsetMs = 0;
            StatusMessage = "Offset and tap history reset to 0 ms.";
        });
        RunChirpMeasureCommand = new RelayCommand(RunChirpMeasure, CanRunChirp);
        ApplyOffsetCommand = new RelayCommand(ApplyOffset, () => _selectedTargetDevice is not null);
    }

    private bool CanRunTest()
        => _selectedReferenceDevice is not null &&
           _selectedTargetDevice is not null &&
           !string.Equals(_selectedReferenceDevice.Id, _selectedTargetDevice.Id, StringComparison.OrdinalIgnoreCase) &&
           !IsMeasuring;

    private bool CanRunChirp()
        => CanRunTest() && _selectedMicDevice is not null;

    private void ToggleBeatSync()
    {
        if (IsBeatPlaying)
        {
            StopBeatSync();
            StatusMessage = $"Beat test stopped. Offset is {OffsetMs} ms — click Apply to save.";
            return;
        }

        if (_selectedReferenceDevice is null || _selectedTargetDevice is null) return;

        _tapSamples.Clear();
        _calibrator.StartBeatSync(_selectedReferenceDevice.Id, _selectedTargetDevice.Id, _offsetMs, out string? error);
        if (error is not null)
        {
            StatusMessage = error;
            IsBeatPlaying = false;
            return;
        }

        IsBeatPlaying = true;
        StatusMessage = "Playing beat clicks! Adjust the slider (or tap Space when you hear the Bluetooth click) until both clicks sound as ONE.";
    }

    private void StopBeatSync()
    {
        _calibrator.StopBeatSync();
        IsBeatPlaying = false;
        IsBeatFlashing = false;
    }

    private void RecordTap()
    {
        int? elapsed = _calibrator.GetMsSinceLastBeat();
        if (!elapsed.HasValue) return;

        int clamped = Math.Clamp(elapsed.Value, 0, 400);
        _tapSamples.Add(clamped);
        if (_tapSamples.Count > 6)
            _tapSamples.RemoveAt(0);

        var sorted = _tapSamples.OrderBy(v => v).ToList();
        int median = sorted[sorted.Count / 2];
        OffsetMs = median;
        StatusMessage = $"Tap {_tapSamples.Count}/6 recorded ({clamped} ms) → median offset {median} ms. Fine-tune with ±1 ms if needed.";
    }

    private async void RunChirpMeasure()
    {
        if (_selectedReferenceDevice is null || _selectedTargetDevice is null || _selectedMicDevice is null)
            return;

        StopBeatSync();
        IsMeasuring = true;
        HasMeasurement = false;
        ConfidenceLabel = string.Empty;
        StatusMessage = "Listening... playing reference chirp then Bluetooth chirp (keep quiet for ~2 seconds).";

        _chirpCts?.Dispose();
        _chirpCts = new CancellationTokenSource();
        CancellationToken token = _chirpCts.Token;

        ChirpMeasurementResult result = await _calibrator.MeasureChirpDeltaAsync(
            _selectedReferenceDevice.Id,
            _selectedTargetDevice.Id,
            _selectedMicDevice.Id,
            token);

        if (_disposed) return;

        await _dispatcher.InvokeAsync(() =>
        {
            IsMeasuring = false;
            StatusMessage = result.Summary;

            if (result.Success)
            {
                OffsetMs = result.MeasuredDelayMs;
                HasMeasurement = true;
                ConfidenceLabel = result.Confidence switch
                {
                    CalibrationConfidence.Good => "Good confidence",
                    CalibrationConfidence.Fair => "Fair confidence",
                    _ => "Low confidence"
                };
            }
            else
            {
                ConfidenceLabel = "Retry needed";
            }
        });
    }

    private void ApplyOffset()
    {
        if (_selectedTargetDevice is null) return;
        StopBeatSync();
        _applyCallback(_selectedTargetDevice.Id, _offsetMs);
        RequestClose?.Invoke();
    }

    private void OnBeatPulsed()
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsBeatPlaying) return;
            IsBeatFlashing = true;
            _flashResetTimer?.Stop();
            _flashResetTimer?.Start();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _calibrator.BeatPulsed -= OnBeatPulsed;
        _flashResetTimer?.Stop();
        try { _chirpCts?.Cancel(); } catch { }
        _chirpCts?.Dispose();
        _calibrator.Dispose();
    }
}
