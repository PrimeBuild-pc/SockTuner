using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Models;
using SockTuner.Services;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Persistence;

/// <summary>
/// One measurement of the match server's UDP flow. Only the figures are kept, never the packets.
/// </summary>
public sealed record GameFlowRecord(
    string GameId,
    string GameName,
    DateTimeOffset Measured,
    string Server,
    string? Region,
    double TickRateHz,
    double WindowSeconds,
    double PacketsPerSecond,
    double MedianMs,
    double P99Ms,
    double LongestMs,
    int Stalls,
    PlayabilityGrade? Grade,
    double? ExcessMs,
    double? LatePercent,
    IReadOnlyList<double>? WorstGapMs = null)
{
    [JsonIgnore]
    public string Verdict => Grade is { } grade ? Loc.T(PlayabilityVerdict.Display(grade)) : "—";

    /// <summary>Null when the capture gives no figures to keep (too few packets, or dropped trace events).</summary>
    public static GameFlowRecord? From(GameTitle game, DateTimeOffset measured, GameFlowCandidate flow, string? region, int lostEvents)
    {
        if (GameFlowClassifier.Irregularity(flow.Flow.ArrivalOffsetsMs, lostEvents) is not { } arrivals) return null;
        var grade = GameFlowClassifier.Grade(flow.Flow.ArrivalOffsetsMs, game.Profile, lostEvents);
        return new(game.Id, game.Name, measured, flow.Endpoint, region, game.Profile.TickRateHz, arrivals.WindowSeconds,
            flow.PacketsPerSecond, arrivals.MedianMs, arrivals.P99Ms, arrivals.LongestMs, arrivals.Stalls,
            grade?.Grade, grade?.ExcessMs, grade?.LatePercent,
            GameFlowClassifier.WorstGapPerSecond(flow.Flow.ArrivalOffsetsMs, lostEvents));
    }
}

/// <summary>Flow measurements in SockTuner's data folder, newest first, capped; stays on this PC.</summary>
public static class GameFlowStore
{
    public const int Capacity = 500;
    private static readonly string DefaultPath = Path.Combine(AppDataRemoval.PublisherDirectory, "SockTuner", "Games", "flows.json");

    public static IReadOnlyList<GameFlowRecord> Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<GameFlowRecord[]>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<GameFlowRecord> Add(GameFlowRecord record, string? path = null)
    {
        path ??= DefaultPath;
        // A capture file can be older than what is already saved.
        var records = new[] { record }.Concat(Load(path)).OrderByDescending(item => item.Measured).Take(Capacity).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(records));
        return records;
    }

    /// <summary>
    /// Each later measurement against the oldest one. Only measurements of one game are comparable,
    /// because the tick rate they were judged against is the game's.
    /// </summary>
    public static IReadOnlyList<string> Compare(IEnumerable<GameFlowRecord> records)
    {
        var ordered = records.OrderBy(record => record.Measured).ToArray();
        if (ordered.Length < 2 || ordered.Any(record => record.GameId != ordered[0].GameId)) return [];
        var first = ordered[0];
        return [.. ordered.Skip(1).Select(record =>
        {
            var late = record.LatePercent - first.LatePercent is { } points
                ? points.ToString("+0.#;-0.#;0", CultureInfo.CurrentCulture) : "—";
            return Loc.F($"{record.Measured.LocalDateTime:g} against {first.Measured.LocalDateTime:g}: 99th percentile gap {record.P99Ms - first.P99Ms:+0.#;-0.#;0} ms, longest gap {record.LongestMs - first.LongestMs:+0;-0;0} ms, late updates {late} points.");
        })];
    }

    public static string ToCsv(IEnumerable<GameFlowRecord> records)
    {
        static string Number(double? value) => value?.ToString("0.0", CultureInfo.InvariantCulture) ?? string.Empty;

        var csv = new StringBuilder("game,measured_utc,server,region,tick_hz,window_s,packets_per_s,median_gap_ms,p99_gap_ms,longest_gap_ms,stalls,grade,excess_ms,late_pct\n");
        foreach (var record in records)
        {
            csv.Append(GameSessionStore.CsvField(record.GameName)).Append(',')
                .Append(record.Measured.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
                .Append(GameSessionStore.CsvField(record.Server)).Append(',').Append(GameSessionStore.CsvField(record.Region)).Append(',')
                .Append(Number(record.TickRateHz)).Append(',').Append(Number(record.WindowSeconds)).Append(',')
                .Append(Number(record.PacketsPerSecond)).Append(',').Append(Number(record.MedianMs)).Append(',')
                .Append(Number(record.P99Ms)).Append(',').Append(Number(record.LongestMs)).Append(',')
                .Append(record.Stalls).Append(',').Append(record.Grade).Append(',')
                .Append(Number(record.ExcessMs)).Append(',').Append(Number(record.LatePercent)).Append('\n');
        }

        return csv.ToString();
    }

    /// <summary>The longest gap of each second, drawn from zero; empty for a record without it.</summary>
    private static string Timeline(GameFlowRecord record)
    {
        if (record.WorstGapMs is not { Count: > 1 } gaps) return string.Empty;
        var highest = Math.Max(gaps.Max(), 1);
        var points = string.Join(' ', gaps.Select((gap, second) => string.Create(CultureInfo.InvariantCulture,
            $"{second * 600d / (gaps.Count - 1):0.#},{80 - gap / highest * 76:0.#}")));
        var title = HtmlEncoder.Default.Encode(string.Create(CultureInfo.InvariantCulture,
            $"{record.GameName}, {record.Measured.UtcDateTime:yyyy-MM-dd HH:mm}: longest gap in each second over {gaps.Count} s, top of the chart {highest:0} ms"));
        return $"<p>{title}</p><svg viewBox=\"0 0 600 80\" width=\"600\" height=\"80\" role=\"img\" aria-label=\"{title}\">"
            + $"<line x1=\"0\" y1=\"80\" x2=\"600\" y2=\"80\" stroke=\"#444\"/><polyline fill=\"none\" stroke=\"#4cc2ff\" stroke-width=\"2\" points=\"{points}\"/></svg>";
    }

    /// <summary>A page that opens in any browser, in English like the app's other reports.</summary>
    public static string ToHtml(IEnumerable<GameFlowRecord> records)
    {
        static string Text(string? value) => HtmlEncoder.Default.Encode(value ?? "—");
        static string Number(double? value) => value?.ToString("0.#", CultureInfo.InvariantCulture) ?? "—";

        var rows = string.Concat(records.Select(record =>
            $"<tr><td>{Text(record.GameName)}</td><td>{record.Measured.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}</td>"
            + $"<td>{Text(record.Server)}</td><td>{Text(record.Region)}</td><td>{Number(record.TickRateHz)}</td>"
            + $"<td>{Text(record.Grade is { } grade ? PlayabilityVerdict.Display(grade) : null)}</td>"
            + $"<td>{Number(record.PacketsPerSecond)}</td><td>{Number(record.MedianMs)}</td><td>{Number(record.P99Ms)}</td>"
            + $"<td>{Number(record.LongestMs)}</td><td>{Number(record.LatePercent)}</td><td>{record.Stalls}</td></tr>"));

        var timelines = string.Concat(records.Select(Timeline));

        return $$"""
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>SockTuner flow measurements</title>
<style>body{font:14px Segoe UI,Arial;background:#111;color:#f2f2f2;margin:32px}h1{font-weight:500}table{border-collapse:collapse;width:100%;margin:12px 0 28px}th,td{border:1px solid #444;padding:8px;text-align:left}th{background:#2b2b2b}.muted{color:#b3b3b3}</style></head>
<body><h1>SockTuner flow measurements</h1>
<p class="muted">Gaps are between packets received from the game server. They include how often the server sends, so they are not pure network jitter. UTC times.</p>
<table><thead><tr><th>Game</th><th>Measured</th><th>Server</th><th>Region</th><th>Tick Hz</th><th>Verdict</th><th>Packets/s</th><th>Median gap ms</th><th>99th percentile ms</th><th>Longest ms</th><th>Late %</th><th>Stalls</th></tr></thead><tbody>{{rows}}</tbody></table>{{timelines}}</body></html>
""";
    }
}
