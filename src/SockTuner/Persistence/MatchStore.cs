using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Persistence;

/// <summary>
/// Recorded matches, newest first. They live in SockTuner's own data folder, which complete removal
/// deletes, and leave the machine only through <see cref="SerializeJson"/>.
/// </summary>
public static class MatchStore
{
    public const int Capacity = 200;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultPath { get; } =
        Path.Combine(AppDataRemoval.PublisherDirectory, "SockTuner", "Matches", "matches.json");

    public static IReadOnlyList<MatchRecord> Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<List<MatchRecord>>(File.ReadAllText(path), Options) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<MatchRecord> Add(MatchRecord record, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        path ??= DefaultPath;
        MatchRecord[] records = [record, .. Load(path).Where(item => item.Id != record.Id).Take(Capacity - 1)];
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(records, Options));
        File.Move(temporary, path, overwrite: true);
        return records;
    }

    public const int SampleFiles = 20;

    /// <summary>The second-by-second figures behind a match, so its conclusions can be checked again. No addresses or program names.</summary>
    public static void SaveSamples(Guid id, MatchEvidence evidence, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path ?? DefaultPath)!, "samples"));
        File.WriteAllText(Path.Combine(directory.FullName, $"{id}.json"),
            JsonSerializer.Serialize(new { evidence.Ticks, evidence.FlowGaps, evidence.TraceError }, Options));
        foreach (var old in directory.GetFiles("*.json").OrderByDescending(file => file.LastWriteTimeUtc).Skip(SampleFiles))
            old.Delete();
    }

    public static string SerializeJson(IReadOnlyList<MatchRecord> records, bool redact) => JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        toolVersion = typeof(MatchStore).Assembly.GetName().Version?.ToString(3),
        redacted = redact,
        matches = redact ? [.. records.Select(Redact)] : records
    }, Options);

    /// <summary>Removes the addresses. Program and driver names stay: they are the finding.</summary>
    internal static MatchRecord Redact(MatchRecord record) => record with
    {
        Server = "[redacted]",
        Gateway = record.Gateway is null ? null : "[redacted]",
        Hop = record.Hop is null ? null : "[redacted]",
        AdapterId = null
    };
}
