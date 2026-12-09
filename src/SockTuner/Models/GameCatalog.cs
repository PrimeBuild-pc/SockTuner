using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SockTuner.Models;

public sealed record PortRange(int From, int To)
{
    public bool Contains(int port) => port >= From && port <= To;

    public override string ToString() => From == To ? $"{From}" : $"{From}–{To}";
}

/// <summary>
/// One title of the community catalogue (<c>Assets/games.json</c>): how to recognise it running,
/// which ports its servers use and how the player picks a region. The tick rate and its evidence
/// stay in <see cref="GameProfiles"/>, so a catalogue entry cannot invent one.
/// </summary>
public sealed record GameTitle(
    string Id,
    string Name,
    IReadOnlyList<string> Executables,
    [property: JsonPropertyName("profile")] string ProfileId,
    string Protocol,
    IReadOnlyList<PortRange> Ports,
    string RegionSelection,
    string? Relay,
    int? SteamAppId,
    string Notes,
    bool RegionFilter = false)
{
    [JsonIgnore] public GameProfile Profile => GameProfiles.Get(ProfileId);

    /// <summary>Valve's Steam Datagram Relay: the visible address is a relay point of presence.</summary>
    public bool UsesSteamRelay => Relay == "steam-sdr" && SteamAppId is > 0;

    public bool IsServerPort(int port) => Ports.Any(range => range.Contains(port));

    public bool Matches(string processName)
    {
        var name = Path.GetFileNameWithoutExtension(processName);
        return Executables.Any(executable =>
            string.Equals(Path.GetFileNameWithoutExtension(executable), name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>A catalogue title seen running, with the process to look at.</summary>
public sealed record RunningGame(GameTitle Game, int ProcessId);

public static class GameCatalog
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly Lazy<IReadOnlyList<GameTitle>> Embedded = new(() =>
    {
        using var stream = typeof(GameCatalog).Assembly.GetManifestResourceStream("SockTuner.Assets.games.json")
            ?? throw new InvalidOperationException("The game catalogue resource is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    public static IReadOnlyList<GameTitle> All => Embedded.Value;

    private sealed record Document(IReadOnlyList<GameTitle>? Games);

    /// <summary>Reads a catalogue and rejects an entry that would break detection or judging.</summary>
    public static IReadOnlyList<GameTitle> Parse(string json)
    {
        var games = JsonSerializer.Deserialize<Document>(json, Options)?.Games
            ?? throw new InvalidDataException("The game catalogue has no 'games' list.");
        foreach (var game in games)
        {
            if (string.IsNullOrWhiteSpace(game.Id) || string.IsNullOrWhiteSpace(game.Name))
                throw new InvalidDataException("Every catalogue entry needs an id and a name.");
            if (game.Executables is not { Count: > 0 } || game.Executables.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException($"{game.Id}: at least one executable name is required.");
            if (game.Ports is null || game.Ports.Any(range => range.From is < 1 or > 65535 || range.To < range.From || range.To > 65535))
                throw new InvalidDataException($"{game.Id}: a port range is out of order or out of range.");
            if (!GameProfiles.All.Any(profile => profile.Id == game.ProfileId))
                throw new InvalidDataException($"{game.Id}: unknown tick-rate profile '{game.ProfileId}'.");
        }

        if (games.Select(game => game.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != games.Count)
            throw new InvalidDataException("Catalogue ids must be unique.");
        return games;
    }

    public static GameTitle? Get(string? id) =>
        All.FirstOrDefault(game => string.Equals(game.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The first catalogue title among running processes (process id, executable name).</summary>
    public static RunningGame? Detect(IEnumerable<(int ProcessId, string ProcessName)> processes, IReadOnlyList<GameTitle>? catalogue = null)
    {
        var games = catalogue ?? All;
        foreach (var (processId, processName) in processes)
        {
            if (games.FirstOrDefault(game => game.Matches(processName)) is { } game) return new(game, processId);
        }

        return null;
    }
}
