using System.IO;
using System.Net.Http;
using System.Text.Json;
using SockTuner.Persistence;

namespace SockTuner.Services;

/// <summary>A Steam Datagram Relay point of presence: where Valve says it is, not an estimate.</summary>
public sealed record SteamRelayPop(string Code, string Description, double Latitude, double Longitude, IReadOnlyList<string> Addresses);

/// <summary>
/// Valve's public relay list (<c>ISteamApps/GetSDRConfig</c>). CS2 and Dota 2 traffic goes to a
/// relay, so the visible address names the relay's city, not the match server. Downloaded only when
/// the user asks, then cached in SockTuner's data folder (the full removal deletes it).
/// </summary>
public static class SteamRelayDirectory
{
    public static string CachePath(int appId) => Path.Combine(AppDataRemoval.PublisherDirectory, "SockTuner", $"steam-sdr-{appId}.json");

    public static IReadOnlyList<SteamRelayPop> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("pops", out var pops) || pops.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The relay list has no points of presence.");

        var result = new List<SteamRelayPop>();
        foreach (var pop in pops.EnumerateObject())
        {
            // "geo" is [longitude, latitude]; a pop without it or without relays cannot be placed.
            if (!pop.Value.TryGetProperty("geo", out var geo) || geo.GetArrayLength() != 2) continue;
            if (!pop.Value.TryGetProperty("relays", out var relays) || relays.ValueKind != JsonValueKind.Array) continue;
            var addresses = relays.EnumerateArray()
                .Select(relay => relay.TryGetProperty("ipv4", out var ip) ? ip.GetString() : null)
                .OfType<string>().ToArray();
            if (addresses.Length == 0) continue;
            var description = pop.Value.TryGetProperty("desc", out var desc) ? desc.GetString() ?? pop.Name : pop.Name;
            result.Add(new(pop.Name, description, geo[1].GetDouble(), geo[0].GetDouble(), addresses));
        }

        return result;
    }

    public static SteamRelayPop? Find(IReadOnlyList<SteamRelayPop> pops, string address) =>
        pops.FirstOrDefault(pop => pop.Addresses.Contains(address, StringComparer.Ordinal));

    /// <summary>The cached list, or null when the user has not downloaded it yet.</summary>
    public static IReadOnlyList<SteamRelayPop>? Cached(int appId)
    {
        try { return File.Exists(CachePath(appId)) ? Parse(File.ReadAllText(CachePath(appId))) : null; }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public static async Task<IReadOnlyList<SteamRelayPop>> DownloadAsync(int appId, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var json = await client.GetStringAsync($"https://api.steampowered.com/ISteamApps/GetSDRConfig/v1/?appid={appId}", cancellationToken);
        var pops = Parse(json);
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath(appId))!);
        await File.WriteAllTextAsync(CachePath(appId), json, cancellationToken);
        return pops;
    }
}
