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
