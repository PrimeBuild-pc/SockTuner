using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Persistence;

/// <summary>
/// One game session as SockTuner measured it: ICMP probes to the match server (or relay) while the
/// game ran. Null figures mean nothing answered, never zero.
/// </summary>
public sealed record GameSession(
    string GameId,
    string GameName,
    DateTimeOffset Started,
    DateTimeOffset Ended,
    string Server,
    string? Region,
    int Sent,
    int Received,
    double? MinimumMs,
    double? AverageMs,
    double? JitterMs,
    double LossPercent,
    int? WifiDisconnects = null,
    int? WifiRoams = null)
{
    public TimeSpan Duration => Ended - Started;

    /// <summary>Summarises the probe samples of one session; Wi-Fi counts stay null unless the game ran over Wi-Fi.</summary>
    public static GameSession From(GameTitle game, DateTimeOffset started, DateTimeOffset ended, string server, string? region,
        IReadOnlyList<ProbeSample> samples, WifiSessionImpact? wifi = null)
    {
        var statistics = ProbeStatistics.Calculate(game.Name, server, samples);
        return new(game.Id, game.Name, started, ended, server, region, statistics.Sent, statistics.Received,
            statistics.MinimumMs, statistics.AverageMs, statistics.JitterMs, statistics.LossPercent,
            wifi?.Disconnects, wifi?.Roams);
    }
}

/// <summary>Session history in SockTuner's data folder, newest first, capped; stays on this PC.</summary>
public static class GameSessionStore
{
    public const int Capacity = 500;
    private static readonly string DefaultPath = Path.Combine(AppDataRemoval.PublisherDirectory, "SockTuner", "Games", "sessions.json");

    public static IReadOnlyList<GameSession> Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<GameSession[]>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<GameSession> Add(GameSession session, string? path = null)
    {
        path ??= DefaultPath;
        var sessions = new[] { session }.Concat(Load(path)).Take(Capacity).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(sessions));
        return sessions;
    }

    internal static string CsvField(string? value) => value is null ? string.Empty
        : value.IndexOfAny([',', '"', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;

    /// <summary>CSV with invariant numbers, for a spreadsheet; the server address is the user's to share or not.</summary>
    public static string ToCsv(IEnumerable<GameSession> sessions)
    {
        static string Number(double? value) => value?.ToString("0.0", CultureInfo.InvariantCulture) ?? string.Empty;
        var csv = new StringBuilder("game,started_utc,duration_min,server,region,sent,received,min_ms,avg_ms,jitter_ms,loss_pct,wifi_disconnects,wifi_roams\n");
        foreach (var session in sessions)
        {
            csv.Append(CsvField(session.GameName)).Append(',')
                .Append(session.Started.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
                .Append(session.Duration.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
                .Append(CsvField(session.Server)).Append(',').Append(CsvField(session.Region)).Append(',')
                .Append(session.Sent).Append(',').Append(session.Received).Append(',')
                .Append(Number(session.MinimumMs)).Append(',').Append(Number(session.AverageMs)).Append(',')
                .Append(Number(session.JitterMs)).Append(',')
                .Append(session.LossPercent.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
                .Append(session.WifiDisconnects).Append(',').Append(session.WifiRoams).Append('\n');
        }

        return csv.ToString();
    }
}
