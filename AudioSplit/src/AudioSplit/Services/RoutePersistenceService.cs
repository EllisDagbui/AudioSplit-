using System.IO;
using System.Text.Json;
using AudioSplit.Models;

namespace AudioSplit.Services;

public sealed class AppSettingsConfig
{
    public int LatencyMs { get; set; } = 20;
    public bool FeedbackGuardEnabled { get; set; } = true;
    public bool AutoAlignOutputs { get; set; } = true;
    public string? LastSelectedInputDeviceId { get; set; }
    public List<SavedInputRoute> SavedInputRoutes { get; set; } = new();
    public string? LastSelectedSplitSourceDeviceId { get; set; }
    public List<SavedOutputSplitRoute> SavedOutputSplitRoutes { get; set; } = new();
    public List<OutputSplitGroup> SavedOutputSplitGroups { get; set; } = new();
}

/// <summary>
/// Offline JSON persistence stored under %LocalAppData%\AudioSplit\config.json.
/// </summary>
public sealed class RoutePersistenceService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _configPath;

    public RoutePersistenceService()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioSplit");
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "config.json");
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

    public void Save(AppSettingsConfig config)
    {
        try
        {
            string json = JsonSerializer.Serialize(config, SerializerOptions);
            File.WriteAllText(_configPath, json);
        }
        catch
        {
            // Keep app functional even if config file is read-only.
        }
    }
}
