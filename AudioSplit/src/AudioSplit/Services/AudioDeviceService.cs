using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using AudioSplit.Models;

namespace AudioSplit.Services;

/// <summary>
/// Manages Windows Core Audio device enumeration and hot-plug notifications
/// via MMDeviceEnumerator and IMMNotificationClient.
/// </summary>
public sealed class AudioDeviceService : IMMNotificationClient, IDisposable
{
    // Standard DEVPKEY_Device_ContainerId from Windows SDK (devpkey.h)
    private static readonly PropertyKey PkeyDeviceContainerId =
        new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    // PKEY_Device_EnumeratorName {a45c254e-df1c-4efd-8020-67d146a850e0}, 24
    private static readonly PropertyKey PkeyDeviceEnumeratorName =
        new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    // PKEY_Device_InstanceId {78c34fc8-104a-4aca-9ea4-524d52996e57}, 256
    private static readonly PropertyKey PkeyDeviceInstanceId =
        new(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);

    private readonly MMDeviceEnumerator _enumerator;
    private readonly object _sync = new();
    private bool _disposed;

    public event Action? DevicesChanged;
    public event Action<string, DeviceState>? DeviceStateChanged;
    public event Action<string>? DeviceRemoved;
    public event Action<DataFlow, Role, string>? DefaultDeviceChanged;
    public event Action<string>? ActivityLogged;

    public AudioDeviceService()
    {
        _enumerator = new MMDeviceEnumerator();
        _enumerator.RegisterEndpointNotificationCallback(this);
    }

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => EnumerateDevices(DataFlow.Capture);

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => EnumerateDevices(DataFlow.Render);

    public MMDevice? TryGetDeviceById(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return null;

        lock (_sync)
        {
            if (_disposed) return null;
            try
            {
                MMDevice device = _enumerator.GetDevice(deviceId);
                if (device.State != DeviceState.Active)
                {
                    device.Dispose();
                    return null;
                }
                return device;
            }
            catch (COMException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }

    public string? GetDefaultDeviceId(DataFlow flow, Role role)
    {
        lock (_sync)
        {
            if (_disposed) return null;
            try
            {
                using MMDevice device = _enumerator.GetDefaultAudioEndpoint(flow, role);
                return device.ID;
            }
            catch
            {
                return null;
            }
        }
    }

    private IReadOnlyList<AudioDeviceInfo> EnumerateDevices(DataFlow flow)
    {
        var list = new List<AudioDeviceInfo>();
        lock (_sync)
        {
            if (_disposed) return list;

            string? defaultConsoleId = TryGetDefaultIdUnsafe(flow, Role.Console);
            string? defaultCommsId = TryGetDefaultIdUnsafe(flow, Role.Communications);

            MMDeviceCollection collection;
            try
            {
                collection = _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            }
            catch (Exception ex)
            {
                ActivityLogged?.Invoke($"Failed to enumerate {flow} devices: {ex.Message}");
                return list;
            }

            try
            {
                foreach (MMDevice device in collection)
                {
                    using (device)
                    {
                        try
                        {
                            string id = device.ID;
                            string containerId = TryReadContainerId(device);
                            int sampleRate = 0;
                            int channels = 0;
                            try
                            {
                                using AudioClient audioClient = device.AudioClient;
                                var mix = audioClient.MixFormat;
                                sampleRate = mix.SampleRate;
                                channels = mix.Channels;
                            }
                            catch
                            {
                                // Some virtual endpoints temporarily deny AudioClient activation.
                            }

                            string friendlyName = SafeFriendlyName(device);
                            string description = SafeDeviceDescription(device);
                            string enumeratorName = TryReadStringProperty(device, PkeyDeviceEnumeratorName);
                            string instanceId = TryReadStringProperty(device, PkeyDeviceInstanceId);
                            DeviceTransportKind transportKind = ClassifyTransport(
                                flow, friendlyName, description, enumeratorName, instanceId);

                            list.Add(new AudioDeviceInfo
                            {
                                Id = id,
                                Flow = flow,
                                FriendlyName = friendlyName,
                                DeviceDescription = description,
                                ContainerId = containerId,
                                EnumeratorName = enumeratorName,
                                TransportKind = transportKind,
                                IsDefaultConsole = string.Equals(id, defaultConsoleId, StringComparison.OrdinalIgnoreCase),
                                IsDefaultCommunications = string.Equals(id, defaultCommsId, StringComparison.OrdinalIgnoreCase),
                                IsActive = device.State == DeviceState.Active,
                                SampleRate = sampleRate,
                                Channels = channels
                            });
                        }
                        catch
                        {
                            // Skip devices that disconnected mid-enumeration.
                        }
                    }
                }
            }
            finally
            {
                if (collection is IDisposable disposableCollection)
                    disposableCollection.Dispose();
            }
        }

        return list
            .OrderByDescending(d => d.IsDefaultConsole)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string? TryGetDefaultIdUnsafe(DataFlow flow, Role role)
    {
        try
        {
            using MMDevice d = _enumerator.GetDefaultAudioEndpoint(flow, role);
            return d.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeFriendlyName(MMDevice device)
    {
        try { return device.FriendlyName; }
        catch { return device.ID; }
    }

    private static string SafeDeviceDescription(MMDevice device)
    {
        try { return device.DeviceFriendlyName; }
        catch { return string.Empty; }
    }

    private static string TryReadStringProperty(MMDevice device, PropertyKey key)
    {
        try
        {
            var store = device.Properties;
            if (store.Contains(key))
            {
                object? val = store[key].Value;
                if (val is string s) return s;
            }
        }
        catch
        {
            // Ignore property store read errors on virtual devices.
        }
        return string.Empty;
    }

    private static DeviceTransportKind ClassifyTransport(
        DataFlow flow,
        string friendlyName,
        string description,
        string enumeratorName,
        string instanceId)
    {
        string lowerName = friendlyName.ToLowerInvariant();
        if (flow == DataFlow.Render &&
            (lowerName.Contains("cable input") || lowerName.Contains("vb-audio virtual cable") || lowerName.Contains("cable in ")))
        {
            return DeviceTransportKind.VirtualHub;
        }

        string enumUpper = enumeratorName.ToUpperInvariant();
        string instUpper = instanceId.ToUpperInvariant();

        if (enumUpper == "BTHHFENUM" || instUpper.Contains("BTHHFENUM"))
            return DeviceTransportKind.BluetoothHandsFree;

        if (enumUpper == "BTHENUM" || instUpper.Contains("BTHENUM"))
            return DeviceTransportKind.BluetoothA2dp;

        // Friendly fallback for Bluetooth devices whose drivers omit enumerator hints.
        string lowerDesc = description.ToLowerInvariant();
        bool looksBluetooth = lowerName.Contains("bluetooth") || lowerDesc.Contains("bluetooth") ||
                              lowerName.Contains("hands-free") || lowerName.Contains("airpods") ||
                              lowerName.Contains("buds") || lowerName.Contains("bt ");
        if (looksBluetooth)
        {
            if (lowerName.Contains("hands-free") || lowerName.Contains("ag audio") || lowerName.Contains("headset ("))
                return DeviceTransportKind.BluetoothHandsFree;
            if (lowerName.Contains("stereo") || lowerName.Contains("headphones") || lowerDesc.Contains("bluetooth"))
                return DeviceTransportKind.BluetoothA2dp;
        }

        return DeviceTransportKind.Wired;
    }

    private static string TryReadContainerId(MMDevice device)
    {
        try
        {
            var store = device.Properties;
            if (store.Contains(PkeyDeviceContainerId))
            {
                object? val = store[PkeyDeviceContainerId].Value;
                if (val is Guid g) return g.ToString();
                if (val is string s) return s;
            }
        }
        catch
        {
            // Ignore property store read errors on virtual devices.
        }
        return string.Empty;
    }

    #region IMMNotificationClient

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        ActivityLogged?.Invoke($"Device state changed ({newState}): {ShortId(deviceId)}");
        DeviceStateChanged?.Invoke(deviceId, newState);
        DevicesChanged?.Invoke();
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
        ActivityLogged?.Invoke($"Audio device connected: {ShortId(pwstrDeviceId)}");
        DevicesChanged?.Invoke();
    }

    public void OnDeviceRemoved(string deviceId)
    {
        ActivityLogged?.Invoke($"Audio device disconnected: {ShortId(deviceId)}");
        DeviceRemoved?.Invoke(deviceId);
        DevicesChanged?.Invoke();
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        ActivityLogged?.Invoke($"Default {flow} ({role}) changed: {ShortId(defaultDeviceId)}");
        DefaultDeviceChanged?.Invoke(flow, role, defaultDeviceId);
        DevicesChanged?.Invoke();
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // Avoid noisy refreshes on unrelated property updates.
    }

    #endregion

    private static string ShortId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "(none)";
        int dot = id.LastIndexOf('.');
        return dot >= 0 && dot < id.Length - 1 ? id[(dot + 1)..] : id;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(this);
            }
            catch
            {
                // Ignore if COM apartment is tearing down.
            }
            _enumerator.Dispose();
        }
    }
}
