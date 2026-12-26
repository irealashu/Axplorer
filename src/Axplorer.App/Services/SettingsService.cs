using System.Text.Json;
using Axplorer.App.Models;

namespace Axplorer.App.Services;

public sealed class AppSettingsData
{
    public string Theme { get; set; } = "System"; // System, Dark, Light
    public string ViewMode { get; set; } = nameof(ExplorerViewMode.Details);
    public bool ShowHidden { get; set; }
    public bool ShowFileExtensions { get; set; } = true;
    public bool ShowInspector { get; set; } = true;
    public bool SplitViewEnabled { get; set; }
    public string GroupBy { get; set; } = "None";
    public string UiFontFamily { get; set; } = "Segoe UI Variable";
    public string MonoFontFamily { get; set; } = "Cascadia Mono";
    public double UiFontSize { get; set; } = 13.0;
    public List<string> PinnedFolders { get; set; } = [];
    public List<string> RecentFolders { get; set; } = [];
    public List<string> OpenTabs { get; set; } = [];
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public AppSettingsData Current { get; private set; } = new();

    public SettingsService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Axplorer");
        Directory.CreateDirectory(dir);
        _settingsPath = Path.Combine(dir, "settings.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettingsData>(json);
                if (loaded is not null) Current = loaded;
            }
        }
        catch
        {
            Current = new AppSettingsData();
        }
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, JsonOpts);
            File.WriteAllText(_settingsPath, json);
        }
        catch { /* non-fatal */ }
    }

    public bool IsPinned(string path) =>
        Current.PinnedFolders.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

    public bool TogglePin(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "HOME") return false;
        int idx = Current.PinnedFolders.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            Current.PinnedFolders.RemoveAt(idx);
            Save();
            return false;
        }
        Current.PinnedFolders.Add(path);
        Save();
        return true;
    }

    public void RecordRecent(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "HOME" || !Directory.Exists(path)) return;
        Current.RecentFolders.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Current.RecentFolders.Insert(0, path);
        if (Current.RecentFolders.Count > 12)
            Current.RecentFolders.RemoveRange(12, Current.RecentFolders.Count - 12);
        Save();
    }
}
