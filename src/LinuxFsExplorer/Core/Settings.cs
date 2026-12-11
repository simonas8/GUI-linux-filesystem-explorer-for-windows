using System;
using System.IO;
using System.Text.Json;

namespace LinuxFsExplorer.Core;

public sealed class Settings
{
    public string? Distro { get; set; }
    public bool ShowHidden { get; set; } = true;
    public bool MountReadOnlyByDefault { get; set; }
    /// <summary>Interface language code ("en" or "el"). English unless changed.</summary>
    public string Language { get; set; } = "en";

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LinuxFsExplorer", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
