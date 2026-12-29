using NAudio.CoreAudioApi;
using AudioSplit.ViewModels;

namespace AudioSplit.Models;

public sealed class AudioDeviceInfo : ObservableObject
{
    private string _friendlyName = string.Empty;
    private bool _isDefaultConsole;
    private bool _isDefaultCommunications;
    private bool _isActive = true;
    private int _sampleRate;
    private int _channels;
    private float _endpointVolume = 1.0f;
    private bool _endpointMuted;
    private float _peakLeft;
    private float _peakRight;
    private bool _suppressUserCallback;

    public required string Id { get; init; }
    public required DataFlow Flow { get; init; }
    public string ContainerId { get; init; } = string.Empty;
    public string DeviceDescription { get; init; } = string.Empty;

    /// <summary>Invoked when the user adjusts the device's Windows volume slider or mute button.</summary>
    public Action<AudioDeviceInfo>? EndpointVolumeChangedByUser { get; set; }

    public string FriendlyName
    {
        get => _friendlyName;
        set
        {
            if (SetProperty(ref _friendlyName, value))
                OnPropertyChanged(nameof(IsVirtualCable));
        }
    }

    public bool IsDefaultConsole
    {
        get => _isDefaultConsole;
        set
        {
            if (SetProperty(ref _isDefaultConsole, value))
            {
                OnPropertyChanged(nameof(RoleBadge));
                OnPropertyChanged(nameof(CanSetDefault));
            }
        }
    }

    public bool IsDefaultCommunications
    {
        get => _isDefaultCommunications;
        set
        {
            if (SetProperty(ref _isDefaultCommunications, value))
                OnPropertyChanged(nameof(RoleBadge));
        }
    }

    public bool CanSetDefault => !IsDefaultConsole;

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public int SampleRate
    {
        get => _sampleRate;
        set
        {
            if (SetProperty(ref _sampleRate, value))
                OnPropertyChanged(nameof(FormatSummary));
        }
    }

    public int Channels
    {
        get => _channels;
        set
        {
            if (SetProperty(ref _channels, value))
                OnPropertyChanged(nameof(FormatSummary));
        }
    }

    public float EndpointVolume
    {
        get => _endpointVolume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (SetProperty(ref _endpointVolume, clamped) && !_suppressUserCallback)
                EndpointVolumeChangedByUser?.Invoke(this);
        }
    }

    public bool EndpointMuted
    {
        get => _endpointMuted;
        set
        {
            if (SetProperty(ref _endpointMuted, value) && !_suppressUserCallback)
                EndpointVolumeChangedByUser?.Invoke(this);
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

    /// <summary>Updates volume/mute from Windows Core Audio notifications without echoing back.</summary>
    public void SetEndpointStateSilent(float volume, bool muted)
    {
        _suppressUserCallback = true;
        try
        {
            float clamped = Math.Clamp(volume, 0f, 1f);
            if (MathF.Abs(_endpointVolume - clamped) > 0.002f)
            {
                _endpointVolume = clamped;
                OnPropertyChanged(nameof(EndpointVolume));
            }
            if (_endpointMuted != muted)
            {
                _endpointMuted = muted;
                OnPropertyChanged(nameof(EndpointMuted));
            }
        }
        finally
        {
            _suppressUserCallback = false;
        }
    }

    public bool IsVirtualCable
    {
        get
        {
            if (Flow != DataFlow.Render) return false;
            string name = FriendlyName.ToLowerInvariant();
            return name.Contains("cable input") || name.Contains("vb-audio virtual cable") || name.Contains("cable in ");
        }
    }

    public string RoleBadge => (IsDefaultConsole, IsDefaultCommunications) switch
    {
        (true, true) => "Default · Comms",
        (true, false) => "Default",
        (false, true) => "Comms Default",
        _ => string.Empty
    };

    public string FormatSummary => SampleRate > 0 && Channels > 0
        ? $"{SampleRate / 1000.0:0.#} kHz · {(Channels == 1 ? "Mono" : Channels == 2 ? "Stereo" : $"{Channels}ch")}"
        : "Format unavailable";

    public override string ToString() => FriendlyName;
}
