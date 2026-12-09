using System.IO;
using System.Net;
using System.Text.Json;
using SockTuner.Persistence;
using SockTuner.Views.Controls;

namespace SockTuner.Services.Diagnosis;

/// <summary>A game server or relay the filter knows about, with where it is and, once measured, its ping.</summary>
/// <param name="Estimated">True when the place comes from IP geolocation rather than the operator's own list.</param>
public sealed record GeoServer(string Address, string Label, double? Latitude, double? Longitude, bool Estimated, double? PingMs = null);

public enum GeoServerDecision { Allowed, AllowedByYou, BlockedByDistance, BlockedByPing, BlockedByYou, Unknown }

public sealed record GeoServerRow(GeoServer Server, double? DistanceKm, GeoServerDecision Decision)
{
    public bool Blocked => Decision is GeoServerDecision.BlockedByDistance or GeoServerDecision.BlockedByPing or GeoServerDecision.BlockedByYou;
}

/// <summary>The user's filter for one game. Zero radius or null ping means that test is off.</summary>
public sealed record GeoFilterSettings(
    string GameId,
    double RadiusKm = 0,
    double? MaxPingMs = null,
    IReadOnlyList<string>? Allowed = null,
    IReadOnlyList<string>? Denied = null,
    bool TurnOffWhenGameCloses = false,
    string? Executable = null)
{
    public IReadOnlyList<string> AllowedAddresses => Allowed ?? [];
    public IReadOnlyList<string> DeniedAddresses => Denied ?? [];
    public bool HasAnyTest => RadiusKm > 0 || MaxPingMs is > 0 || DeniedAddresses.Count > 0;
}

/// <summary>
/// Decides, server by server, what the region filter blocks. Only servers the filter knows (the
/// operator's relay list or servers seen in your own matches) can be blocked, never a whole process
/// or the local network. A server with no known place and no ping is left alone: the filter does
/// not guess.
/// </summary>
public static class GeoFilterPlanner
{
    public static IReadOnlyList<GeoServerRow> Decide(IEnumerable<GeoServer> servers, GeoFilterSettings settings,
        (double Latitude, double Longitude)? me)
    {
        var allowed = settings.AllowedAddresses.ToHashSet(StringComparer.Ordinal);
        var denied = settings.DeniedAddresses.ToHashSet(StringComparer.Ordinal);
        return [.. servers
            .Where(server => IPAddress.TryParse(server.Address, out var address) && !GeoIpDatabase.IsPrivate(address))
            .DistinctBy(server => server.Address)
            .Select(server =>
            {
                double? distance = me is { } here && server is { Latitude: { } latitude, Longitude: { } longitude }
                    ? MapProjection.DistanceKm(here.Latitude, here.Longitude, latitude, longitude)
                    : null;
                var decision = allowed.Contains(server.Address) ? GeoServerDecision.AllowedByYou
                    : denied.Contains(server.Address) ? GeoServerDecision.BlockedByYou
                    : settings.MaxPingMs is > 0 && server.PingMs > settings.MaxPingMs ? GeoServerDecision.BlockedByPing
                    : settings.RadiusKm > 0 && distance > settings.RadiusKm ? GeoServerDecision.BlockedByDistance
                    : distance is null && server.PingMs is null ? GeoServerDecision.Unknown
                    : GeoServerDecision.Allowed;
                return new GeoServerRow(server, distance, decision);
            })
            .OrderBy(row => row.DistanceKm ?? double.MaxValue)];
    }

    public static IReadOnlyList<string> BlockedAddresses(IEnumerable<GeoServerRow> rows) =>
        [.. rows.Where(row => row.Blocked).Select(row => row.Server.Address).Order(StringComparer.Ordinal)];
}

/// <summary>Filter settings and servers seen in matches, per game, in SockTuner's data folder.</summary>
public static class GeoFilterStore
{
    private static readonly string Folder = Path.Combine(AppDataRemoval.PublisherDirectory, "SockTuner", "Games");
    private const int MaximumSightings = 300;

    public static GeoFilterSettings Load(string gameId, string? folder = null) =>
        Read<GeoFilterSettings>(Path.Combine(folder ?? Folder, $"geofilter-{gameId}.json")) ?? new GeoFilterSettings(gameId);

    public static void Save(GeoFilterSettings settings, string? folder = null) =>
        Write(Path.Combine(folder ?? Folder, $"geofilter-{settings.GameId}.json"), settings);

    /// <summary>Servers met in this game's matches, newest first; the monitor lists them.</summary>
    public static IReadOnlyList<GeoServer> Sightings(string gameId, string? folder = null) =>
        Read<GeoServer[]>(Path.Combine(folder ?? Folder, $"servers-{gameId}.json")) ?? [];

    public static IReadOnlyList<GeoServer> AddSighting(string gameId, GeoServer server, string? folder = null)
    {
        var sightings = new[] { server }.Concat(Sightings(gameId, folder).Where(item => item.Address != server.Address))
            .Take(MaximumSightings).ToArray();
        Write(Path.Combine(folder ?? Folder, $"servers-{gameId}.json"), sightings);
        return sightings;
    }

    private static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value));
    }
}
