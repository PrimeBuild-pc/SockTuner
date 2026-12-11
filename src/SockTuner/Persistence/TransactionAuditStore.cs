using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SockTuner.Models;
using SockTuner.Services;

namespace SockTuner.Persistence;

public enum TransactionAuditOutcome
{
    Unknown,
    ApplySucceeded,
    ApplyFailed,
    RollbackSucceeded,
    RollbackFailed,
    ApplyPending
}

public sealed record AuditStoredValue(
    [property: JsonRequired] bool Exists,
    [property: JsonRequired] string Value);

public sealed record AuditedSettingChange(
    [property: JsonRequired] string SettingId,
    [property: JsonRequired] string? TargetId,
    [property: JsonRequired] AuditStoredValue Before,
    [property: JsonRequired] AuditStoredValue After,
    [property: JsonRequired] ChangeSource Source);

public sealed record TransactionAuditEntry(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] DateTimeOffset RecordedAt,
    [property: JsonRequired] TransactionAuditOutcome Outcome,
    [property: JsonRequired] Guid SnapshotId,
    [property: JsonRequired] IReadOnlyList<AuditedSettingChange> Changes,
    [property: JsonRequired] string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UndoOf = null);

public sealed class TransactionAuditStore
{
    // 2: setting values became text so NDIS REG_SZ keywords can be audited exactly.
    // Schema 1 entries are rejected by Validate and skipped on Load.
    private const int SchemaVersion = 2;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string _directory;

    private static readonly string FolderTail = Path.Combine("PrimeBuild", "SockTuner", "TransactionAudit");

    /// <summary>This user's audit folder — the one the undo and history views read.</summary>
    internal static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderTail);

    public TransactionAuditStore() : this(DefaultDirectory) { }

    internal TransactionAuditStore(string directory) => _directory = directory;

    /// <summary>
    /// The audit folder handed to the elevated worker on its command line. Elevating with another
    /// administrator's credentials runs the worker as that account, whose own profile the launching
    /// user never reads, so the change could not be undone. Only a full path to a SockTuner audit
    /// folder is accepted, so the argument cannot aim the worker's writes anywhere else.
    /// </summary>
    internal static TransactionAuditStore ForWorker(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        if (!string.Equals(fullPath, directory, StringComparison.OrdinalIgnoreCase)
            || !fullPath.EndsWith(Path.DirectorySeparatorChar + FolderTail, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The audit folder is not a SockTuner transaction audit folder.", nameof(directory));
        }

        return new TransactionAuditStore(fullPath);
    }

    internal FileStream LockWorker()
    {
        Directory.CreateDirectory(_directory);
        return new FileStream(Path.Combine(_directory, ".worker.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    internal void SavePending(SettingSnapshot snapshot) => Write(Create(
        TransactionAuditOutcome.ApplyPending, snapshot, null, snapshot.Id));

    public TransactionAuditEntry SaveApply(ApplyResult result, int maximumEntries = 100) => Save(
        result.Success ? TransactionAuditOutcome.ApplySucceeded : TransactionAuditOutcome.ApplyFailed,
        result.Snapshot,
        result.Error,
        maximumEntries, result.Snapshot.Id);

    public TransactionAuditEntry SaveRollback(
        SettingSnapshot snapshot,
        IReadOnlyList<string> errors,
        int maximumEntries = 100,
        Guid? undoOf = null) => Save(
            errors.Count == 0 ? TransactionAuditOutcome.RollbackSucceeded : TransactionAuditOutcome.RollbackFailed,
            snapshot,
            errors.Count == 0 ? null : string.Join("; ", errors),
        maximumEntries, Guid.NewGuid(), undoOf);

    public static TransactionAuditEntry? FindLatestReversibleApply(
        IEnumerable<TransactionAuditEntry> entries, Func<TransactionAuditEntry, bool>? matches = null)
    {
        var ordered = entries.OrderBy(entry => entry.RecordedAt).ToArray();
        var undone = FindUndoneApplies(ordered);
        return ordered.LastOrDefault(entry =>
            CanUndo(entry) && !undone.ContainsKey(entry.Id) && (matches?.Invoke(entry) ?? true));
    }

    internal static bool CanUndo(TransactionAuditEntry entry) =>
        entry.Outcome is TransactionAuditOutcome.ApplySucceeded or TransactionAuditOutcome.ApplyPending;

    internal static bool IsReversibleApply(TransactionAuditEntry entry, IReadOnlyList<TransactionAuditEntry> entries) =>
        entries.Any(item => item.Id == entry.Id && CanUndo(item))
        && !FindUndoneApplies(entries.OrderBy(item => item.RecordedAt)).ContainsKey(entry.Id);

    internal bool CanRestore(Guid id, IReadOnlyList<WorkerSettingOperation> changes)
    {
        var entries = Load();
        var entry = entries.FirstOrDefault(item => item.Id == id);
        return entry is not null && IsReversibleApply(entry, entries)
            && entry.Changes.Count == changes.Count && entry.Changes.All(change => changes.Any(candidate =>
                string.Equals(candidate.SettingId, change.SettingId, StringComparison.Ordinal)
                && string.Equals(candidate.TargetId, change.TargetId, StringComparison.OrdinalIgnoreCase)
                && candidate.Expected == new WorkerStoredValue(change.After.Exists, change.After.Value)
                && candidate.Desired == new WorkerStoredValue(change.Before.Exists, change.Before.Value)));
    }

    internal bool NeedsRemovalWarning()
    {
        try
        {
            var entries = Directory.GetFiles(_directory, "*.json").Select(TryLoad).ToArray();
            return entries.Any(entry => entry is null)
                || FindLatestReversibleApply(entries.OfType<TransactionAuditEntry>()) is not null;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public IReadOnlyList<TransactionAuditEntry> Load()
    {
        if (!Directory.Exists(_directory)) return [];
        try
        {
            return Directory.GetFiles(_directory, "*.json").Select(TryLoad)
                .Where(entry => entry is not null)
                .Cast<TransactionAuditEntry>()
                .OrderByDescending(entry => entry.RecordedAt)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Dictionary<Guid, Guid> FindUndoneApplies(IEnumerable<TransactionAuditEntry> ordered)
    {
        var active = new List<TransactionAuditEntry>();
        var undone = new Dictionary<Guid, Guid>();
        foreach (var entry in ordered)
        {
            if (CanUndo(entry)) active.Add(entry);
            if (entry.Outcome != TransactionAuditOutcome.RollbackSucceeded) continue;

            var index = active.FindLastIndex(apply => (entry.UndoOf is null || entry.UndoOf == apply.Id)
                && Inverts(apply, entry));
            if (index < 0) continue;
            undone.Add(active[index].Id, entry.Id);
            active.RemoveAt(index);
        }
        return undone;
    }

    private static bool Inverts(TransactionAuditEntry apply, TransactionAuditEntry rollback) =>
        apply.Changes.Count == rollback.Changes.Count
        && apply.Changes.All(change => rollback.Changes.Any(candidate =>
            string.Equals(candidate.SettingId, change.SettingId, StringComparison.Ordinal)
            && string.Equals(candidate.TargetId, change.TargetId, StringComparison.OrdinalIgnoreCase)
            && candidate.Before == change.After
            && candidate.After == change.Before));

    private TransactionAuditEntry Save(
        TransactionAuditOutcome outcome,
        SettingSnapshot snapshot,
        string? error,
        int maximumEntries,
        Guid id,
        Guid? undoOf = null)
    {
        maximumEntries = Math.Clamp(maximumEntries, 1, 1000);
        var entry = Create(outcome, snapshot, error, id, undoOf);
        Write(entry);

        var history = Load();
        var undone = FindUndoneApplies(history.Reverse());
        var rollbackToApply = undone.ToDictionary(pair => pair.Value, pair => pair.Key);
        foreach (var old in history.Skip(maximumEntries).Reverse())
        {
            if (CanUndo(old) && !undone.ContainsKey(old.Id)) continue;
            try
            {
                // If a completed apply cannot be deleted, it still needs its rollback record.
                if (!rollbackToApply.TryGetValue(old.Id, out var applyId) || !File.Exists(PathFor(applyId)))
                    File.Delete(PathFor(old.Id));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return entry;
    }

    private static TransactionAuditEntry Create(TransactionAuditOutcome outcome, SettingSnapshot snapshot,
        string? error, Guid id, Guid? undoOf = null) => new(
            SchemaVersion,
            id,
            DateTimeOffset.Now,
            outcome,
            snapshot.Id,
            snapshot.Changes.Select(change => new AuditedSettingChange(
                change.Definition.Id,
                change.Address.TargetId,
                new AuditStoredValue(change.Before.Exists, change.Before.Value),
                new AuditStoredValue(change.After.Exists, change.After.Value),
                change.Source)).ToArray(),
            error, undoOf);

    private void Write(TransactionAuditEntry entry)
    {
        Validate(entry);
        Directory.CreateDirectory(_directory);
        var path = PathFor(entry.Id);
        var temporaryPath = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entry, Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private TransactionAuditEntry? TryLoad(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entry = JsonSerializer.Deserialize<TransactionAuditEntry>(stream, Options);
            if (entry is null || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var fileId)
                || entry.Id != fileId)
            {
                throw new InvalidDataException("Audit identity does not match its file.");
            }

            Validate(entry);
            return entry;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                          or JsonException or InvalidDataException
                                          or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            // Skipped, never deleted: an entry this version cannot read may come from a newer one
            // (switching from the preview channel back to stable), and it is the only record of
            // what to undo. Rejecting it is enough to keep it out of every rollback decision.
            return null;
        }
    }

    private static void Validate(TransactionAuditEntry entry)
    {
        if (entry.SchemaVersion != SchemaVersion || entry.Id == Guid.Empty || entry.SnapshotId == Guid.Empty
            || entry.RecordedAt == default
            || entry.Outcome == TransactionAuditOutcome.Unknown || !Enum.IsDefined(entry.Outcome)
            || entry.Changes is not { Count: > 0 and <= 100 } || entry.UndoOf == Guid.Empty)
        {
            throw new InvalidDataException("Transaction audit envelope is invalid.");
        }

        // Structural checks only. History records what happened, so it must stay readable after a
        // driver update removes a keyword or the catalog changes; anything replayed from here goes
        // back through the transaction service, which re-validates against the live system.
        var targets = new HashSet<(string SettingId, string? TargetId)>();
        foreach (var change in entry.Changes)
        {
            if (change is null || change.Before is null || change.After is null
                || string.IsNullOrWhiteSpace(change.SettingId)
                || change.Source == ChangeSource.Unknown || !Enum.IsDefined(change.Source)
                || change.Before.Value is null || change.After.Value is null
                || (!change.Before.Exists && change.Before.Value.Length != 0)
                || (!change.After.Exists && change.After.Value.Length != 0)
                || !targets.Add((change.SettingId, change.TargetId)))
            {
                throw new InvalidDataException("Transaction audit change is invalid.");
            }
        }
    }

    private string PathFor(Guid id) => Path.Combine(_directory, $"{id:N}.json");
}
