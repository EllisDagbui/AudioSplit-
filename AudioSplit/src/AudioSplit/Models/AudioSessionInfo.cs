using System.Windows.Media;
using NAudio.CoreAudioApi.Interfaces;
using AudioSplit.ViewModels;

namespace AudioSplit.Models;

public sealed class AudioSessionInfo : ObservableObject
{
    private string _displayName = string.Empty;
    private string _currentOutputDeviceId = string.Empty;
    private string _currentOutputDeviceName = string.Empty;
    private string? _assignedOutputDeviceId;
    private AudioSessionState _state;
    private float _volume = 1.0f;
    private bool _isMuted;
    private float _peakLevel;
    private bool _suppressCallbacks;

    public required uint ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string? ExecutablePath { get; init; }
    public ImageSource? Icon { get; init; }
    public bool IsSystemSounds { get; init; }
    public required string SessionKey { get; init; }

    public Action<AudioSessionInfo, float, bool>? VolumeChangedByUser { get; set; }
    public Action<AudioSessionInfo, string?>? OutputDeviceChangedByUser { get; set; }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string CurrentOutputDeviceId
    {
        get => _currentOutputDeviceId;
        set => SetProperty(ref _currentOutputDeviceId, value);
    }

    public string CurrentOutputDeviceName
    {
        get => _currentOutputDeviceName;
        set => SetProperty(ref _currentOutputDeviceName, value);
    }

    public const string SystemDefaultSelectionKey = "__SYSTEM_DEFAULT__";

    /// <summary>
    /// Null/empty represents "System Default". Setting via UI triggers real Windows AudioPolicyConfig routing.
    /// </summary>
    public string? AssignedOutputDeviceId
    {
        get => _assignedOutputDeviceId;
        set
        {
            if (SetProperty(ref _assignedOutputDeviceId, value))
            {
                OnPropertyChanged(nameof(HasCustomRoute));
                OnPropertyChanged(nameof(AssignedOutputDeviceSelectionKey));
                if (!_suppressCallbacks)
                    OutputDeviceChangedByUser?.Invoke(this, value);
            }
        }
    }

    /// <summary>
    /// Non-null key for WPF ComboBox SelectedValue binding so "System Default" always stays selected reliably.
    /// </summary>
    public string AssignedOutputDeviceSelectionKey
    {
        get => string.IsNullOrWhiteSpace(_assignedOutputDeviceId) ? SystemDefaultSelectionKey : _assignedOutputDeviceId;
        set => AssignedOutputDeviceId = string.IsNullOrWhiteSpace(value) || value == SystemDefaultSelectionKey ? null : value;
    }

    public bool HasCustomRoute => !string.IsNullOrWhiteSpace(_assignedOutputDeviceId);

    public AudioSessionState State
    {
        get => _state;
        set => SetProperty(ref _state, value);
    }

    public float Volume
    {
        get => _volume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (SetProperty(ref _volume, clamped) && !_suppressCallbacks)
                VolumeChangedByUser?.Invoke(this, clamped, _isMuted);
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value) && !_suppressCallbacks)
                VolumeChangedByUser?.Invoke(this, _volume, value);
        }
    }

    public float PeakLevel
    {
        get => _peakLevel;
        set => SetProperty(ref _peakLevel, Math.Clamp(value, 0f, 1f));
    }

    public void UpdateFromAudioSession(float volume, bool isMuted, AudioSessionState state, string? assignedEndpointId)
    {
        _suppressCallbacks = true;
        try
        {
            Volume = volume;
            IsMuted = isMuted;
            State = state;
            AssignedOutputDeviceId = assignedEndpointId;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SetAssignedOutputSilent(string? endpointId)
    {
        _suppressCallbacks = true;
        try
        {
            AssignedOutputDeviceId = endpointId;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }
}

public sealed class OutputChoiceOption : ObservableObject
{
    private string _displayName = string.Empty;

    public string? DeviceId { get; init; }
    public string SelectionKey => string.IsNullOrWhiteSpace(DeviceId)
        ? AudioSessionInfo.SystemDefaultSelectionKey
        : DeviceId;

    public required string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public bool IsSystemDefaultOption => string.IsNullOrWhiteSpace(DeviceId);

    public override string ToString() => DisplayName;
}
