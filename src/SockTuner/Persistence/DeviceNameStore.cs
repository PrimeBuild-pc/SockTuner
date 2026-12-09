using System.IO;
using System.Text.Json;

namespace SockTuner.Persistence;

/// <summary>
/// Names the user gave to devices on the home network, keyed by MAC address. Local only: no report
/// or export reads this file, and the full removal deletes it with the rest of SockTuner's data.
/// </summary>
public static class DeviceNameStore
{
    private static readonly string DefaultPath = Path.Combine(AppDataRemoval.PublisherDirectory, "SockTuner", "Devices", "names.json");

    public static Dictionary<string, string> Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            var names = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) : null;
            return new Dictionary<string, string>(names ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Sets or, with an empty name, forgets the name of one device.</summary>
    public static void Set(string mac, string? name, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(mac)) return;
        path ??= DefaultPath;
        var names = Load(path);
        if (string.IsNullOrWhiteSpace(name)) names.Remove(mac);
        else names[mac] = name.Trim();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(names));
    }
}
