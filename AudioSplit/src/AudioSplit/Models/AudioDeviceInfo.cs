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

    public required string Id { get; init; }
    public required DataFlow Flow { get; init; }
    public string ContainerId { get; init; } = string.Empty;
    public string DeviceDescription { get; init; } = string.Empty;

    public string FriendlyName
    {
        get => _friendlyName;
        set => SetProperty(ref _friendlyName, value);
    }

    public bool IsDefaultConsole
    {
        get => _isDefaultConsole;
        set
        {
            if (SetProperty(ref _isDefaultConsole, value))
                OnPropertyChanged(nameof(RoleBadge));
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
