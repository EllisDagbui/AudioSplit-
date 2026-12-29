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
    private float _peakLevel;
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

    public string SourceKindBadge => SourceKind == SplitSourceKind.App ? "APP" : "SYSTEM";
    public bool IsAppSource => SourceKind == SplitSourceKind.App;

    public Action<OutputSplitRoute>? SettingsChanged { get; set; }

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

    public float PeakLevel
    {
        get => _peakLevel;
        set => SetProperty(ref _peakLevel, Math.Clamp(value, 0f, 1f));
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
