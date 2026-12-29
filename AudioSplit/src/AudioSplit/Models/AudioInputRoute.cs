using AudioSplit.ViewModels;

namespace AudioSplit.Models;

public sealed class AudioInputRoute : ObservableObject
{
    private float _volume = 1.0f;
    private bool _isMuted;
    private float _peakLevel;
    private RouteStatus _status = RouteStatus.Stopped;
    private string? _statusMessage;
    private int _bufferLatencyMs;
    private bool _isFeedbackWarning;

    public string RouteId { get; } = Guid.NewGuid().ToString("N");
    public required string InputDeviceId { get; init; }
    public required string InputDeviceName { get; init; }
    public required string OutputDeviceId { get; init; }
    public required string OutputDeviceName { get; init; }

    public Action<AudioInputRoute>? VolumeOrMuteChanged { get; set; }

    public float Volume
    {
        get => _volume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1.5f);
            if (SetProperty(ref _volume, clamped))
                VolumeOrMuteChanged?.Invoke(this);
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
                VolumeOrMuteChanged?.Invoke(this);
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

    public bool IsFeedbackWarning
    {
        get => _isFeedbackWarning;
        set => SetProperty(ref _isFeedbackWarning, value);
    }
}

public sealed class SavedInputRoute
{
    public string InputDeviceId { get; set; } = string.Empty;
    public string OutputDeviceId { get; set; } = string.Empty;
    public float Volume { get; set; } = 1.0f;
    public bool IsMuted { get; set; }
}

public sealed class DeviceSelectionItem : ObservableObject
{
    private bool _isSelected;
    private bool _isPotentialFeedbackPair;

    public required AudioDeviceInfo Device { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsPotentialFeedbackPair
    {
        get => _isPotentialFeedbackPair;
        set => SetProperty(ref _isPotentialFeedbackPair, value);
    }
}
