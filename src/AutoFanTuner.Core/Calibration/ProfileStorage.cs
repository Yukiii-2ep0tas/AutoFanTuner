using System.Text.Json;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Calibration;

public static class ProfileStorage
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static string DefaultProfileDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoFanTuner", "profiles");

    public static string SaveCheckpoint(CalibrationProfile profile, string? directory = null)
    {
        var dir = directory ?? DefaultProfileDirectory;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "latest_profile.json");
        var json = JsonSerializer.Serialize(profile, JsonOpts);
        File.WriteAllText(path, json);
        return path;
    }

    public static string SaveProfile(CalibrationProfile profile, string? directory = null)
    {
        var dir = directory ?? DefaultProfileDirectory;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "latest_profile.json");
        var archive = Path.Combine(dir, $"profile_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        var json = JsonSerializer.Serialize(profile, JsonOpts);
        File.WriteAllText(path, json);
        File.WriteAllText(archive, json);
        return path;
    }

    public static CalibrationProfile? LoadLatestProfile(string? directory = null)
    {
        var dir = directory ?? DefaultProfileDirectory;
        var path = Path.Combine(dir, "latest_profile.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<CalibrationProfile>(File.ReadAllText(path), JsonOpts);
        }
        catch
        {
            return null;
        }
    }
}
