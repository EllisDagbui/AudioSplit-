using NAudio.CoreAudioApi;
using AudioSplit.Models;

namespace AudioSplit.Services;

/// <summary>
/// Maintains a cached pool of active MMDevice handles so reading real Windows
/// endpoint volume, mute state, and stereo L/R peak meters never leaks COM RCWs
/// or stalls the UI thread.
/// </summary>
public sealed class EndpointVolumeService : IDisposable
{
    private sealed class CachedEndpoint : IDisposable
    {
        public required string DeviceId { get; init; }
        public required MMDevice Device { get; init; }
        public required AudioEndpointVolumeNotificationDelegate Handler { get; init; }
        public bool Subscribed { get; set; }
        public float Volume { get; set; } = 1.0f;
        public bool Muted { get; set; }

        public void Dispose()
        {
            if (Subscribed)
            {
                try { Device.AudioEndpointVolume.OnVolumeNotification -= Handler; } catch { }
                Subscribed = false;
            }
            try { Device.Dispose(); } catch { }
        }
    }

    private readonly AudioDeviceService _deviceService;
    private readonly Dictionary<string, CachedEndpoint> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private bool _disposed;

    /// <summary>Raised on Core Audio notification thread when Windows changes an endpoint's volume or mute.</summary>
    public event Action<string, float, bool>? EndpointVolumeChanged;

    public EndpointVolumeService(AudioDeviceService deviceService)
    {
        _deviceService = deviceService;
    }

    /// <summary>
    /// Ensures cached MMDevice handles match the active endpoint IDs, disposing any removed devices.
    /// Must be called from a background thread.
    /// </summary>
    public Dictionary<string, (float Volume, bool Muted)> SyncEndpoints(IEnumerable<string> activeDeviceIds)
    {
        var desired = new HashSet<string>(activeDeviceIds, StringComparer.OrdinalIgnoreCase);
        var toDispose = new List<CachedEndpoint>();
        var snapshot = new Dictionary<string, (float Volume, bool Muted)>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            if (_disposed) return snapshot;

            foreach (string key in _cache.Keys.ToList())
            {
                if (!desired.Contains(key))
                {
                    toDispose.Add(_cache[key]);
                    _cache.Remove(key);
                }
            }

            foreach (string id in desired)
            {
                if (_cache.TryGetValue(id, out CachedEndpoint? existing))
                {
                    snapshot[id] = (existing.Volume, existing.Muted);
                    continue;
                }

                MMDevice? device = _deviceService.TryGetDeviceById(id);
                if (device is null) continue;

                try
                {
                    var volObj = device.AudioEndpointVolume;
                    float vol = Math.Clamp(volObj.MasterVolumeLevelScalar, 0f, 1f);
                    bool muted = volObj.Mute;

                    AudioEndpointVolumeNotificationDelegate handler = data =>
                    {
                        float newVol = Math.Clamp(data.MasterVolume, 0f, 1f);
                        bool newMuted = data.Muted;
                        lock (_sync)
                        {
                            if (_cache.TryGetValue(id, out CachedEndpoint? entry))
                            {
                                entry.Volume = newVol;
                                entry.Muted = newMuted;
                            }
                        }
                        EndpointVolumeChanged?.Invoke(id, newVol, newMuted);
                    };

                    volObj.OnVolumeNotification += handler;
                    var entry = new CachedEndpoint
                    {
                        DeviceId = id,
                        Device = device,
                        Handler = handler,
                        Subscribed = true,
                        Volume = vol,
                        Muted = muted
                    };
                    _cache[id] = entry;
                    snapshot[id] = (vol, muted);
                }
                catch
                {
                    try { device.Dispose(); } catch { }
                }
            }
        }

        foreach (CachedEndpoint stale in toDispose)
            stale.Dispose();

        return snapshot;
    }

    public bool TrySetVolumeAndMute(string deviceId, float volume, bool muted)
    {
        float clamped = Math.Clamp(volume, 0f, 1f);
        lock (_sync)
        {
            if (_disposed || !_cache.TryGetValue(deviceId, out CachedEndpoint? entry))
                return false;

            try
            {
                var volObj = entry.Device.AudioEndpointVolume;
                if (MathF.Abs(volObj.MasterVolumeLevelScalar - clamped) > 0.002f)
                    volObj.MasterVolumeLevelScalar = clamped;
                if (volObj.Mute != muted)
                    volObj.Mute = muted;

                entry.Volume = clamped;
                entry.Muted = muted;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Reads live stereo L/R peak levels from cached endpoint meters without allocating COM wrappers.
    /// Designed to be called from a background polling tick.
    /// </summary>
    public Dictionary<string, (float Left, float Right)> ReadStereoPeaks()
    {
        var peaks = new Dictionary<string, (float Left, float Right)>(StringComparer.OrdinalIgnoreCase);
        lock (_sync)
        {
            if (_disposed) return peaks;

            foreach (var (id, entry) in _cache)
            {
                try
                {
                    var meter = entry.Device.AudioMeterInformation;
                    float master = Math.Clamp(meter.MasterPeakValue, 0f, 1f);
                    var ch = meter.PeakValues;
                    float left = master;
                    float right = master;
                    if (ch is not null && ch.Count >= 2)
                    {
                        left = Math.Clamp(ch[0], 0f, 1f);
                        right = Math.Clamp(ch[1], 0f, 1f);
                    }
                    else if (ch is not null && ch.Count == 1)
                    {
                        left = right = Math.Clamp(ch[0], 0f, 1f);
                    }

                    if (entry.Muted)
                    {
                        left = 0f;
                        right = 0f;
                    }

                    peaks[id] = (left, right);
                }
                catch
                {
                    peaks[id] = (0f, 0f);
                }
            }
        }
        return peaks;
    }

    public void Dispose()
    {
        List<CachedEndpoint> toDispose;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = _cache.Values.ToList();
            _cache.Clear();
        }

        foreach (CachedEndpoint entry in toDispose)
            entry.Dispose();
    }
}
