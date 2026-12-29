using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Services.Diagnosis;

namespace SockTuner.Persistence;

/// <summary>The setting an on/off test is flipping right now, kept on disk so an interrupted test can be undone.</summary>
public sealed record OnOffJournal(Guid AdapterId, string SettingId, string Original, string Tested);

/// <summary>Local files of the on/off test: the pending restore and the results for the compatibility report.</summary>
public sealed class OnOffTestStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string _directory;

    public OnOffTestStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrimeBuild", "SockTuner", "OnOffTest"))
    { }

    internal OnOffTestStore(string directory) => _directory = directory;

    private string JournalPath => Path.Combine(_directory, "pending-restore.json");
    private string ResultsPath => Path.Combine(_directory, "results.json");

    public OnOffJournal? LoadJournal() => Load<OnOffJournal>(JournalPath);

    public void SaveJournal(OnOffJournal journal) => Save(JournalPath, journal);

    public void ClearJournal() => File.Delete(JournalPath);

    public IReadOnlyList<OnOffResult> LoadResults() => Load<OnOffResult[]>(ResultsPath) ?? [];

    /// <summary>Keeps one result per adapter and setting: the latest.</summary>
    public void SaveResult(OnOffResult result) => Save(ResultsPath, LoadResults()
        .Where(old => old.AdapterId != result.AdapterId || old.Keyword != result.Keyword)
        .Append(result).ToArray());

    // An unreadable file is no file: a damaged journal cannot say what to write back.
    private static T? Load<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null;
        }
        catch (JsonException) { return null; }
    }

    private void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(_directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));
        File.Move(temporary, path, overwrite: true);
    }
}
