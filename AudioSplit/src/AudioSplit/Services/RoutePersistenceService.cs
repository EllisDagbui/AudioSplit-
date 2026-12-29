using System.IO;
using System.Text.Json;
using System.Threading;
using AudioSplit.Models;

namespace AudioSplit.Services;

public sealed class AppSettingsConfig
{
    public int? LatencyMs { get; set; }
    public int WiredLatencyMs { get; set; } = 30;
    public int BluetoothLatencyMs { get; set; } = 60;
    public Dictionary<string, DeviceLatencyProfile> DeviceLatencyProfiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public bool FeedbackGuardEnabled { get; set; } = true;
    public bool AutoAlignOutputs { get; set; } = true;
    public float MasterVolume { get; set; } = 1.0f;
    public bool MasterMuted { get; set; }
    public bool SplitterMixerView { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public string? VirtualHubDeviceId { get; set; }
    public string? PreviousDefaultOutputDeviceId { get; set; }
    public string? LastSelectedInputDeviceId { get; set; }
    public List<SavedInputRoute> SavedInputRoutes { get; set; } = new();
    public string? LastSelectedSplitSourceDeviceId { get; set; }
    public List<SavedOutputSplitRoute> SavedOutputSplitRoutes { get; set; } = new();
    public List<OutputSplitGroup> SavedOutputSplitGroups { get; set; } = new();
}

/// <summary>
/// Offline JSON persistence stored under %LocalAppData%\AudioSplit\config.json.
/// Supports debounced background saves with atomic temp-file swap so slider drags
/// and quick toggles never block the WPF UI thread or corrupt configuration files.
/// </summary>
public sealed class RoutePersistenceService : IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _configPath;
    private readonly string _tempPath;
    private readonly object _writeLock = new();
    private readonly object _timerLock = new();
    private System.Threading.Timer? _debounceTimer;
    private AppSettingsConfig? _pendingConfig;
    private bool _disposed;

    public RoutePersistenceService()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioSplit");
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "config.json");
        _tempPath = Path.Combine(dir, "config.json.tmp");
    }

    public AppSettingsConfig Load()
    {
        try
        {
            if (!File.Exists(_configPath))
                return new AppSettingsConfig();

            string json = File.ReadAllText(_configPath);
            return JsonSerializer.Deserialize<AppSettingsConfig>(json, SerializerOptions) ?? new AppSettingsConfig();
        }
        catch
        {
            return new AppSettingsConfig();
        }
    }

    /// <summary>Queues a debounced (~350 ms trailing) background write.</summary>
    public void ScheduleSave(AppSettingsConfig config)
    {
        lock (_timerLock)
        {
            if (_disposed) return;
            _pendingConfig = config;
            if (_debounceTimer is null)
            {
                _debounceTimer = new System.Threading.Timer(
                    _ => FlushPending(),
                    null,
                    dueTime: 350,
                    period: Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(dueTime: 350, period: Timeout.Infinite);
            }
        }
    }

    /// <summary>Immediately writes the given config atomically (used on app exit).</summary>
    public void Save(AppSettingsConfig config)
    {
        lock (_timerLock)
        {
            _pendingConfig = null;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        WriteAtomic(config);
    }

    private void FlushPending()
    {
        AppSettingsConfig? toWrite;
        lock (_timerLock)
        {
            toWrite = _pendingConfig;
            _pendingConfig = null;
        }

        if (toWrite is not null)
            WriteAtomic(toWrite);
    }

    private void WriteAtomic(AppSettingsConfig config)
    {
        lock (_writeLock)
        {
            try
            {
                string json = JsonSerializer.Serialize(config, SerializerOptions);
                File.WriteAllText(_tempPath, json);
                File.Move(_tempPath, _configPath, overwrite: true);
            }
            catch
            {
                // Keep app functional even if config file is temporarily locked or read-only.
                try
                {
                    if (File.Exists(_tempPath))
                        File.Delete(_tempPath);
                }
                catch { }
            }
        }
    }

    public void Dispose()
    {
        AppSettingsConfig? pending;
        lock (_timerLock)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _pendingConfig;
            _pendingConfig = null;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        if (pending is not null)
            WriteAtomic(pending);
    }
}
