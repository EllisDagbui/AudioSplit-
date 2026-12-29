using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using AudioSplit.Interop;
using AudioSplit.Models;

namespace AudioSplit.Services;

/// <summary>
/// Enumerates running applications producing audio across all active playback endpoints
/// using Windows Audio Session APIs (IAudioSessionManager2) and redirects per-app output
/// devices in real time via Windows.Media.Internal.AudioPolicyConfig.
/// </summary>
public sealed class AudioSessionService : IDisposable
{
    private sealed class SessionHandle : IDisposable
    {
        public required AudioSessionControl Control { get; init; }
        public required string DeviceId { get; init; }
        public required uint ProcessId { get; init; }
        public required string SessionKey { get; init; }
        public SessionEventProxy? EventProxy { get; set; }

        public void Dispose()
        {
            try
            {
                if (EventProxy is not null)
                    Control.UnRegisterEventClient(EventProxy);
            }
            catch { }

            try { Control.Dispose(); } catch { }
        }
    }

    private sealed class SessionEventProxy : IAudioSessionEventsHandler
    {
        private readonly Action _onChanged;
        public SessionEventProxy(Action onChanged) => _onChanged = onChanged;

        public void OnVolumeChanged(float volume, bool isMuted) => _onChanged();
        public void OnDisplayNameChanged(string displayName) => _onChanged();
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        public void OnStateChanged(AudioSessionState state) => _onChanged();
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) => _onChanged();
    }

    private readonly AudioDeviceService _deviceService;
    private readonly AudioPolicyConfig _policyConfig;
    private readonly List<SessionHandle> _activeHandles = new();
    private readonly List<MMDevice> _watchedDevices = new();
    private readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxIconCacheEntries = 256;
    private readonly object _sync = new();
    private readonly int _ownProcessId = Environment.ProcessId;
    private bool _disposed;

    public bool IsPerAppRoutingSupported => _policyConfig.IsSupported;
    public string RoutingBackendInfo => _policyConfig.IsSupported
        ? $"AudioPolicyConfig ({_policyConfig.ActiveVariant})"
        : _policyConfig.InitializationError ?? "Unavailable";

    public event Action? SessionsChanged;

    public AudioSessionService(AudioDeviceService deviceService)
    {
        _deviceService = deviceService;
        _policyConfig = new AudioPolicyConfig();
    }

    public IReadOnlyList<AudioSessionInfo> EnumerateSessions()
    {
        lock (_sync)
        {
            if (_disposed)
                return Array.Empty<AudioSessionInfo>();

            ReleaseHandlesUnsafe();

            var grouped = new Dictionary<string, (AudioSessionInfo Info, float Peak)>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<AudioDeviceInfo> outputs = _deviceService.GetOutputDevices();

            foreach (AudioDeviceInfo outputInfo in outputs)
            {
                MMDevice? mmDevice = _deviceService.TryGetDeviceById(outputInfo.Id);
                if (mmDevice is null)
                    continue;

                _watchedDevices.Add(mmDevice);

                AudioSessionManager manager;
                try
                {
                    manager = mmDevice.AudioSessionManager;
                    manager.OnSessionCreated += OnNativeSessionCreated;
                }
                catch
                {
                    continue;
                }

                SessionCollection sessions;
                try
                {
                    manager.RefreshSessions();
                    sessions = manager.Sessions;
                }
                catch
                {
                    continue;
                }

                for (int i = 0; i < sessions.Count; i++)
                {
                    AudioSessionControl control;
                    try
                    {
                        control = sessions[i];
                    }
                    catch
                    {
                        continue;
                    }

                    uint pid;
                    bool isSystemSounds;
                    AudioSessionState state;
                    try
                    {
                        pid = control.GetProcessID;
                        isSystemSounds = control.IsSystemSoundsSession;
                        state = control.State;
                    }
                    catch
                    {
                        control.Dispose();
                        continue;
                    }

                    // Exclude our own routing host process and expired sessions.
                    if ((pid == _ownProcessId && !isSystemSounds) || state == AudioSessionState.AudioSessionStateExpired)
                    {
                        control.Dispose();
                        continue;
                    }

                    string key = isSystemSounds ? "SYSTEM_SOUNDS" : $"PID:{pid}";
                    SessionEventProxy? registeredProxy = null;
                    var proxy = new SessionEventProxy(() => SessionsChanged?.Invoke());
                    try
                    {
                        control.RegisterEventClient(proxy);
                        registeredProxy = proxy;
                    }
                    catch { }

                    _activeHandles.Add(new SessionHandle
                    {
                        Control = control,
                        DeviceId = outputInfo.Id,
                        ProcessId = pid,
                        SessionKey = key,
                        EventProxy = registeredProxy
                    });

                    float volume = 1.0f;
                    bool muted = false;
                    float peak = 0f;
                    try
                    {
                        volume = control.SimpleAudioVolume.Volume;
                        muted = control.SimpleAudioVolume.Mute;
                        peak = control.AudioMeterInformation.MasterPeakValue;
                    }
                    catch { }

                    if (grouped.TryGetValue(key, out var existing))
                    {
                        // Prefer displaying an active session's device and state.
                        if (state == AudioSessionState.AudioSessionStateActive &&
                            existing.Info.State != AudioSessionState.AudioSessionStateActive)
                        {
                            existing.Info.CurrentOutputDeviceId = outputInfo.Id;
                            existing.Info.CurrentOutputDeviceName = outputInfo.FriendlyName;
                            existing.Info.UpdateFromAudioSession(volume, muted, state, existing.Info.AssignedOutputDeviceId);
                        }
                        if (peak > existing.Peak)
                            grouped[key] = (existing.Info, peak);
                        continue;
                    }

                    (string displayName, string processName, string? exePath) = ResolveAppMetadata(control, pid, isSystemSounds);
                    string? assignedEndpoint = isSystemSounds
                        ? null
                        : _policyConfig.GetPersistedDefaultAudioEndpoint(pid, DataFlow.Render);

                    var info = new AudioSessionInfo
                    {
                        ProcessId = pid,
                        ProcessName = processName,
                        ExecutablePath = exePath,
                        Icon = isSystemSounds ? null : GetCachedIcon(exePath),
                        IsSystemSounds = isSystemSounds,
                        SessionKey = key,
                        DisplayName = displayName,
                        CurrentOutputDeviceId = outputInfo.Id,
                        CurrentOutputDeviceName = outputInfo.FriendlyName,
                        VolumeChangedByUser = SetSessionVolumeAndMute,
                        OutputDeviceChangedByUser = null // Attached by MainViewModel so UI surfaces errors clearly.
                    };

                    info.UpdateFromAudioSession(volume, muted, state, assignedEndpoint);
                    info.PeakLevel = peak;
                    grouped[key] = (info, peak);
                }
            }

            return grouped.Values
                .OrderByDescending(v => v.Info.State == AudioSessionState.AudioSessionStateActive)
                .ThenBy(v => v.Info.IsSystemSounds)
                .ThenBy(v => v.Info.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(v => v.Info)
                .ToList();
        }
    }

    public bool TryRedirectApplication(AudioSessionInfo session, string? targetOutputDeviceId, out string? error)
    {
        if (session.IsSystemSounds || session.ProcessId == 0)
        {
            error = "System Sounds follows the Windows default playback device and cannot be individually redirected.";
            return false;
        }

        return _policyConfig.TrySetPersistedDefaultAudioEndpoint(
            session.ProcessId,
            DataFlow.Render,
            targetOutputDeviceId,
            out error);
    }

    public bool TryResetAllApplicationRoutes(out string? error)
    {
        return _policyConfig.TryClearAllPersistedEndpoints(out error);
    }

    public void SetSessionVolumeAndMute(AudioSessionInfo session, float volume, bool muted)
    {
        lock (_sync)
        {
            foreach (SessionHandle handle in _activeHandles)
            {
                if (!string.Equals(handle.SessionKey, session.SessionKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    handle.Control.SimpleAudioVolume.Volume = Math.Clamp(volume, 0f, 1f);
                    handle.Control.SimpleAudioVolume.Mute = muted;
                }
                catch
                {
                    // Session may have just closed.
                }
            }
        }
    }

    public void PollSessionPeaks(IEnumerable<AudioSessionInfo> visibleSessions)
    {
        var peaksByKey = new Dictionary<string, (float Peak, AudioSessionState State)>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            foreach (SessionHandle handle in _activeHandles)
            {
                try
                {
                    float p = handle.Control.AudioMeterInformation.MasterPeakValue;
                    AudioSessionState st = handle.Control.State;
                    if (!peaksByKey.TryGetValue(handle.SessionKey, out var cur) || p > cur.Peak || st == AudioSessionState.AudioSessionStateActive)
                    {
                        peaksByKey[handle.SessionKey] = (Math.Max(p, cur.Peak), st == AudioSessionState.AudioSessionStateActive ? st : cur.State);
                    }
                }
                catch
                {
                    // Session exited.
                }
            }
        }

        foreach (AudioSessionInfo session in visibleSessions)
        {
            if (peaksByKey.TryGetValue(session.SessionKey, out var metrics))
            {
                session.PeakLevel = metrics.Peak;
                session.State = metrics.State;
            }
            else
            {
                session.PeakLevel = 0f;
            }
        }
    }

    private void OnNativeSessionCreated(object sender, IAudioSessionControl newSession)
    {
        SessionsChanged?.Invoke();
    }

    private (string DisplayName, string ProcessName, string? ExePath) ResolveAppMetadata(
        AudioSessionControl control,
        uint pid,
        bool isSystemSounds)
    {
        if (isSystemSounds)
            return ("System Sounds", "System", null);

        string displayName = string.Empty;
        try
        {
            string rawDisplay = control.DisplayName;
            if (!string.IsNullOrWhiteSpace(rawDisplay) && !rawDisplay.StartsWith('@'))
                displayName = rawDisplay;
        }
        catch { }

        string processName = $"PID {pid}";
        string? exePath = Win32Native.TryGetProcessExecutablePath(pid);

        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;

            if (string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var versionInfo = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(versionInfo.FileDescription))
                    displayName = versionInfo.FileDescription;
            }

            if (string.IsNullOrWhiteSpace(displayName))
                displayName = proc.MainWindowTitle;
        }
        catch
        {
            // Process may have exited or denied access.
        }

        if (string.IsNullOrWhiteSpace(displayName))
            displayName = processName;

        return (displayName.Trim(), processName, exePath);
    }

    private ImageSource? GetCachedIcon(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return null;

        if (_iconCache.TryGetValue(exePath, out ImageSource? cached))
            return cached;

        if (_iconCache.Count >= MaxIconCacheEntries)
            _iconCache.Clear();

        ImageSource? icon = Win32Native.TryExtractFileIcon(exePath);
        _iconCache[exePath] = icon;
        return icon;
    }

    private void ReleaseHandlesUnsafe()
    {
        foreach (SessionHandle handle in _activeHandles)
            handle.Dispose();
        _activeHandles.Clear();

        foreach (MMDevice device in _watchedDevices)
        {
            try { device.AudioSessionManager.OnSessionCreated -= OnNativeSessionCreated; } catch { }
            try { device.Dispose(); } catch { }
        }
        _watchedDevices.Clear();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseHandlesUnsafe();
        }
        _policyConfig.Dispose();
    }
}
