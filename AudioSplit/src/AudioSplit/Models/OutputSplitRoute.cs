using AudioSplit.ViewModels;

namespace AudioSplit.Models;

public enum SplitSourceKind
{
    Device,
    App
}

public sealed class OutputSplitRoute : ObservableObject
{
    private float _volume = 1.0f;
    private bool _isMuted;
    private int _delayMs;
    private float _bassDb;
    private float _midDb;
    private float _trebleDb;
    private float _balance;
    private bool _isEqExpanded;
    private bool _isLatencyExpanded;
    private bool _isVirtualHub;
    private DeviceTransportKind _transportKind = DeviceTransportKind.Wired;
    private int? _customBufferMs;
    private bool _useExclusiveMode;
    private int _calibratedDelayMs;
    private int _autoAlignDelayMs;
    private string _activeModeLabel = "Shared";
    private float _peakLevel;
    private float _peakLeft;
    private float _peakRight;
    private RouteStatus _status = RouteStatus.Stopped;
    private string? _statusMessage;
    private int _bufferLatencyMs;
    private uint _sourceProcessId;

    public string RouteId { get; } = Guid.NewGuid().ToString("N");
    public SplitSourceKind SourceKind { get; init; } = SplitSourceKind.Device;

    /// <summary>Device endpoint ID for System Audio splits (or app's known endpoint ID for App splits).</summary>
    public string SourceDeviceId { get; init; } = string.Empty;

    /// <summary>Display name of the mirrored source (device name or app name).</summary>
    public required string SourceDeviceName { get; init; }

    public uint SourceProcessId
    {
        get => _sourceProcessId;
        set
        {
            if (SetProperty(ref _sourceProcessId, value))
                OnPropertyChanged(nameof(SourceKey));
        }
    }

    public string SourceProcessName { get; init; } = string.Empty;
    public string? SourceExecutablePath { get; init; }

    public required string TargetDeviceId { get; init; }
    public required string TargetDeviceName { get; init; }

    public string SourceKey => SourceKind == SplitSourceKind.App
        ? $"app:{SourceProcessId}"
        : $"dev:{SourceDeviceId}";

    public bool IsVirtualHub
    {
        get => _isVirtualHub;
        set
        {
            if (SetProperty(ref _isVirtualHub, value))
                OnPropertyChanged(nameof(SourceKindBadge));
        }
    }

    public string SourceKindBadge => SourceKind == SplitSourceKind.App
        ? "APP"
        : (IsVirtualHub ? "HUB" : "SYSTEM");

    public bool IsAppSource => SourceKind == SplitSourceKind.App;

    public Action<OutputSplitRoute>? SettingsChanged { get; set; }
    public Action<OutputSplitRoute, bool>? LatencyProfileChanged { get; set; }

    public DeviceTransportKind TransportKind
    {
        get => _transportKind;
        set
        {
            if (SetProperty(ref _transportKind, value))
            {
                OnPropertyChanged(nameof(IsBluetooth));
                OnPropertyChanged(nameof(IsBluetoothHandsFree));
                OnPropertyChanged(nameof(SupportsExclusiveMode));
                OnPropertyChanged(nameof(TransportBadge));
                OnPropertyChanged(nameof(ExclusiveModeTooltip));
                OnPropertyChanged(nameof(BufferOverrideOptions));
            }
        }
    }

    public bool IsBluetooth =>
        _transportKind is DeviceTransportKind.BluetoothA2dp or DeviceTransportKind.BluetoothHandsFree;

    public bool IsBluetoothHandsFree =>
        _transportKind == DeviceTransportKind.BluetoothHandsFree;

    public bool SupportsExclusiveMode =>
        _transportKind == DeviceTransportKind.Wired;

    public string TransportBadge => _transportKind switch
    {
        DeviceTransportKind.BluetoothA2dp => "BT",
        DeviceTransportKind.BluetoothHandsFree => "BT HFP",
        DeviceTransportKind.VirtualHub => "HUB",
        _ => "WIRED"
    };

    public string ExclusiveModeTooltip => _transportKind switch
    {
        DeviceTransportKind.BluetoothA2dp =>
            "Windows Bluetooth A2DP requires Shared Mode; Exclusive Mode is unavailable for wireless headsets.",
        DeviceTransportKind.BluetoothHandsFree =>
            "Bluetooth Hands-Free (HFP) uses low-bandwidth mono voice quality. Switch to the stereo BT endpoint if available.",
        DeviceTransportKind.VirtualHub =>
            "Virtual cables run in Shared Mode to accept Windows audio.",
        _ =>
            "Bypass the Windows shared mixer (~10–25 ms lower latency on wired/USB DACs). Falls back to Shared if busy."
    };

    public IReadOnlyList<BufferChoiceOption> BufferOverrideOptions => IsBluetooth
        ? BluetoothBufferChoices
        : WiredBufferChoices;

    private static readonly BufferChoiceOption[] WiredBufferChoices =
    {
        new(null, "Auto (Global)"),
        new(10, "10 ms"),
        new(20, "20 ms"),
        new(30, "30 ms"),
        new(40, "40 ms"),
        new(60, "60 ms"),
        new(80, "80 ms")
    };

    private static readonly BufferChoiceOption[] BluetoothBufferChoices =
    {
        new(null, "Auto (Global)"),
        new(30, "30 ms"),
        new(40, "40 ms"),
        new(60, "60 ms"),
        new(80, "80 ms"),
        new(120, "120 ms"),
        new(160, "160 ms")
    };

    public int? CustomBufferMs
    {
        get => _customBufferMs;
        set
        {
            if (SetProperty(ref _customBufferMs, value))
            {
                OnPropertyChanged(nameof(LatencyBadgeText));
                LatencyProfileChanged?.Invoke(this, true);
            }
        }
    }

    public bool UseExclusiveMode
    {
        get => _useExclusiveMode;
        set
        {
            bool effective = value && SupportsExclusiveMode;
            if (SetProperty(ref _useExclusiveMode, effective))
            {
                OnPropertyChanged(nameof(LatencyBadgeText));
                LatencyProfileChanged?.Invoke(this, true);
            }
        }
    }

    public int CalibratedDelayMs
    {
        get => _calibratedDelayMs;
        set
        {
            int clamped = Math.Clamp(value, 0, 400);
            if (SetProperty(ref _calibratedDelayMs, clamped))
            {
                OnPropertyChanged(nameof(HasCalibration));
                OnPropertyChanged(nameof(LatencyBadgeText));
                LatencyProfileChanged?.Invoke(this, false);
            }
        }
    }

    public bool HasCalibration => _calibratedDelayMs > 0;

    public int AutoAlignDelayMs
    {
        get => _autoAlignDelayMs;
        set
        {
            if (SetProperty(ref _autoAlignDelayMs, Math.Max(0, value)))
                OnPropertyChanged(nameof(AutoAlignSummary));
        }
    }

    public string AutoAlignSummary => _autoAlignDelayMs > 0
        ? $"Auto-align +{_autoAlignDelayMs} ms"
        : "Auto-align 0 ms (solo / reference)";

    public string ActiveModeLabel
    {
        get => _activeModeLabel;
        set
        {
            if (SetProperty(ref _activeModeLabel, value))
                OnPropertyChanged(nameof(LatencyBadgeText));
        }
    }

    public bool IsLatencyExpanded
    {
        get => _isLatencyExpanded;
        set => SetProperty(ref _isLatencyExpanded, value);
    }

    public string LatencyBadgeText
    {
        get
        {
            string buf = _customBufferMs.HasValue ? $"{_customBufferMs.Value} ms" : "Auto";
            string mode = _useExclusiveMode && SupportsExclusiveMode ? "Excl" : "Shared";
            return _calibratedDelayMs > 0
                ? $"{buf} · {mode} · Lag {_calibratedDelayMs} ms"
                : $"{buf} · {mode}";
        }
    }

    public void SetLatencyProfileSilent(int? customBufferMs, bool useExclusiveMode, int calibratedDelayMs)
    {
        if (SetProperty(ref _customBufferMs, customBufferMs, nameof(CustomBufferMs)))
            OnPropertyChanged(nameof(LatencyBadgeText));

        bool clampedExclusive = useExclusiveMode && SupportsExclusiveMode;
        if (SetProperty(ref _useExclusiveMode, clampedExclusive, nameof(UseExclusiveMode)))
            OnPropertyChanged(nameof(LatencyBadgeText));

        int clampedLag = Math.Clamp(calibratedDelayMs, 0, 400);
        if (SetProperty(ref _calibratedDelayMs, clampedLag, nameof(CalibratedDelayMs)))
        {
            OnPropertyChanged(nameof(HasCalibration));
            OnPropertyChanged(nameof(LatencyBadgeText));
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1.5f);
            if (SetProperty(ref _volume, clamped))
                SettingsChanged?.Invoke(this);
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
                SettingsChanged?.Invoke(this);
        }
    }

    public int DelayMs
    {
        get => _delayMs;
        set
        {
            int clamped = Math.Clamp(value, 0, 300);
            if (SetProperty(ref _delayMs, clamped))
                SettingsChanged?.Invoke(this);
        }
    }

    public float BassDb
    {
        get => _bassDb;
        set
        {
            float clamped = Math.Clamp(value, -12f, 12f);
            if (SetProperty(ref _bassDb, clamped))
            {
                OnPropertyChanged(nameof(HasCustomTone));
                SettingsChanged?.Invoke(this);
            }
        }
    }

    public float MidDb
    {
        get => _midDb;
        set
        {
            float clamped = Math.Clamp(value, -12f, 12f);
            if (SetProperty(ref _midDb, clamped))
            {
                OnPropertyChanged(nameof(HasCustomTone));
                SettingsChanged?.Invoke(this);
            }
        }
    }

    public float TrebleDb
    {
        get => _trebleDb;
        set
        {
            float clamped = Math.Clamp(value, -12f, 12f);
            if (SetProperty(ref _trebleDb, clamped))
            {
                OnPropertyChanged(nameof(HasCustomTone));
                SettingsChanged?.Invoke(this);
            }
        }
    }

    /// <summary>Stereo balance from -1.0 (full Left) through 0.0 (Center) to +1.0 (full Right).</summary>
    public float Balance
    {
        get => _balance;
        set
        {
            float clamped = Math.Clamp(value, -1f, 1f);
            if (SetProperty(ref _balance, clamped))
            {
                OnPropertyChanged(nameof(HasCustomTone));
                SettingsChanged?.Invoke(this);
            }
        }
    }

    public bool HasCustomTone =>
        MathF.Abs(_bassDb) > 0.05f ||
        MathF.Abs(_midDb) > 0.05f ||
        MathF.Abs(_trebleDb) > 0.05f ||
        MathF.Abs(_balance) > 0.02f;

    public bool IsEqExpanded
    {
        get => _isEqExpanded;
        set => SetProperty(ref _isEqExpanded, value);
    }

    public void ResetEqAndBalance()
    {
        bool changed = false;
        if (SetProperty(ref _bassDb, 0f, nameof(BassDb))) changed = true;
        if (SetProperty(ref _midDb, 0f, nameof(MidDb))) changed = true;
        if (SetProperty(ref _trebleDb, 0f, nameof(TrebleDb))) changed = true;
        if (SetProperty(ref _balance, 0f, nameof(Balance))) changed = true;
        if (changed)
        {
            OnPropertyChanged(nameof(HasCustomTone));
            SettingsChanged?.Invoke(this);
        }
    }

    public float PeakLevel
    {
        get => _peakLevel;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_peakLevel - clamped) > 0.002f || (clamped == 0f && _peakLevel != 0f))
            {
                _peakLevel = clamped;
                OnPropertyChanged();
            }
        }
    }

    public float PeakLeft
    {
        get => _peakLeft;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_peakLeft - clamped) > 0.002f || (clamped == 0f && _peakLeft != 0f))
            {
                _peakLeft = clamped;
                OnPropertyChanged();
            }
        }
    }

    public float PeakRight
    {
        get => _peakRight;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_peakRight - clamped) > 0.002f || (clamped == 0f && _peakRight != 0f))
            {
                _peakRight = clamped;
                OnPropertyChanged();
            }
        }
    }

    public RouteStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
                OnPropertyChanged(nameof(IsActive));
        }
    }

    public bool IsActive => Status == RouteStatus.Active;

    public string? StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public int BufferLatencyMs
    {
        get => _bufferLatencyMs;
        set => SetProperty(ref _bufferLatencyMs, value);
    }
}

public sealed class SavedOutputSplitRoute
{
    public SplitSourceKind SourceKind { get; set; } = SplitSourceKind.Device;
    public string SourceDeviceId { get; set; } = string.Empty;
    public string SourceDisplayName { get; set; } = string.Empty;
    public string SourceProcessName { get; set; } = string.Empty;
    public string? SourceExecutablePath { get; set; }
    public string TargetDeviceId { get; set; } = string.Empty;
    public string TargetDeviceName { get; set; } = string.Empty;
    public float Volume { get; set; } = 1.0f;
    public bool IsMuted { get; set; }
    public int DelayMs { get; set; }
    public float BassDb { get; set; }
    public float MidDb { get; set; }
    public float TrebleDb { get; set; }
    public float Balance { get; set; }
}

public sealed class OutputSplitGroup
{
    public string GroupId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public List<SavedOutputSplitRoute> Routes { get; set; } = new();

    public string Summary
    {
        get
        {
            int count = Routes.Count;
            if (count == 0) return "Empty group";
            bool hasApp = Routes.Any(r => r.SourceKind == SplitSourceKind.App);
            bool hasDev = Routes.Any(r => r.SourceKind == SplitSourceKind.Device);
            string kind = (hasApp, hasDev) switch
            {
                (true, true) => "System + App",
                (true, false) => "App",
                _ => "System"
            };
            return $"{count} output{(count == 1 ? "" : "s")} · {kind}";
        }
    }
}

public sealed class SplitTargetSelectionItem : ObservableObject
{
    private bool _isSelected;
    private bool _isSourceDevice;

    public required AudioDeviceInfo Device { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsSourceDevice
    {
        get => _isSourceDevice;
        set
        {
            if (SetProperty(ref _isSourceDevice, value) && value)
                IsSelected = false;
        }
    }
}

public sealed record BufferChoiceOption(int? Value, string Label)
{
    public override string ToString() => Label;
}
