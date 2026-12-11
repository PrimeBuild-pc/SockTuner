using SockTuner.Models;
using SockTuner.Persistence;
using SockTuner.Services;

namespace SockTuner.Tests;

public sealed class TransactionAuditStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"socktuner-audit-{Guid.NewGuid():N}");

    [Fact]
    public void SaveApply_PersistsExactTypedChangeWithoutRegistryAddress()
    {
        var store = new TransactionAuditStore(_directory);
        var result = Result(success: true);

        var saved = store.SaveApply(result);
        var loaded = Assert.Single(store.Load());
        var change = Assert.Single(loaded.Changes);

        Assert.Equal(saved.Id, loaded.Id);
        Assert.Equal(saved.RecordedAt, loaded.RecordedAt);
        Assert.Equal(TransactionAuditOutcome.ApplySucceeded, loaded.Outcome);
        Assert.Equal(result.Snapshot.Id, loaded.SnapshotId);
        Assert.Equal("mmcss.system-responsiveness", change.SettingId);
        Assert.Equal(new AuditStoredValue(true, "20"), change.Before);
        Assert.Equal(new AuditStoredValue(true, "10"), change.After);
        Assert.DoesNotContain("registryPath", File.ReadAllText(Directory.GetFiles(_directory).Single()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SaveRollback_RecordsFailureAndBoundsHistory()
    {
        var store = new TransactionAuditStore(_directory);
        store.SaveApply(Result(success: false), maximumEntries: 2);
        store.SaveApply(Result(success: false), maximumEntries: 2);

        var saved = store.SaveRollback(Result(success: true).Snapshot, ["verification failed"], maximumEntries: 2);
        var entries = store.Load();

        Assert.Equal(2, entries.Count);
        Assert.Equal(TransactionAuditOutcome.RollbackFailed, saved.Outcome);
        Assert.Contains("verification failed", saved.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TrimKeepsAppliesStillReversibleAndDoesNotBringBackAnUndoneApply()
    {
        var store = new TransactionAuditStore(_directory);
        var apply = store.SaveApply(Result(success: true));
        for (var index = 0; index < 4; index++) store.SaveApply(Result(success: false), maximumEntries: 2);

        Assert.Equal(apply.Id, TransactionAuditStore.FindLatestReversibleApply(store.Load())?.Id);
        Assert.True(store.NeedsRemovalWarning());

        var snapshot = Result(success: true).Snapshot;
        var change = Assert.Single(snapshot.Changes);
        var inverse = change with { Before = change.After, After = change.Before };
        store.SaveRollback(snapshot with { Changes = [inverse] }, [], maximumEntries: 1, undoOf: apply.Id);
        store.SaveApply(Result(success: false), maximumEntries: 1);

        Assert.False(store.NeedsRemovalWarning());
        Assert.DoesNotContain(store.Load(), entry => entry.Id == apply.Id);
    }

    [Fact]
    public void SaveApply_DoesNotReportFailureAfterCurrentEntryWasCommitted()
    {
        var store = new TransactionAuditStore(_directory);
        var first = store.SaveApply(Result(success: false));
        var firstPath = Path.Combine(_directory, $"{first.Id:N}.json");
        File.SetAttributes(firstPath, FileAttributes.ReadOnly);
        try
        {
            var second = store.SaveApply(Result(success: true), maximumEntries: 1);

            Assert.True(File.Exists(Path.Combine(_directory, $"{second.Id:N}.json")));
        }
        finally
        {
            File.SetAttributes(firstPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Load_SkipsStructurallyUnknownAuditWithoutDeletingIt()
    {
        var store = new TransactionAuditStore(_directory);
        var saved = store.SaveApply(Result(success: true));
        var path = Directory.GetFiles(_directory).Single();
        var json = File.ReadAllText(path).Replace($"\"id\": \"{saved.Id}\",", $"\"id\": \"{saved.Id}\",\n  \"command\": \"cmd.exe\",");
        File.WriteAllText(path, json);

        var entries = store.Load();

        Assert.Empty(entries);
        // A newer version may have written it; it stays for that version to read.
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"relative\PrimeBuild\SockTuner\TransactionAudit")]
    [InlineData(@"C:\Users\a\AppData\Local\PrimeBuild\SockTuner\TransactionAudit\..\..\..\Microsoft")]
    public void ForWorker_RefusesAFolderThatIsNotAnAuditFolder(string directory)
    {
        Assert.Throws<ArgumentException>(() => TransactionAuditStore.ForWorker(directory));
    }

    [Fact]
    public void ForWorker_AcceptsTheLaunchingUsersAuditFolder()
    {
        Assert.NotNull(TransactionAuditStore.ForWorker(TransactionAuditStore.DefaultDirectory));
    }

    [Fact]
    public void Load_RejectsOmittedExactValue()
    {
        var store = new TransactionAuditStore(_directory);
        store.SaveApply(Result(success: true));
        var path = Directory.GetFiles(_directory).Single();
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"before\": {", "\"omittedBefore\": {"));

        Assert.Empty(store.Load());
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void FindLatestReversibleApply_SkipsAnApplyAlreadyUndone()
    {
        var start = DateTimeOffset.Parse("2026-09-26T10:00:00Z");
        var oldApply = Entry(TransactionAuditOutcome.ApplySucceeded, start, "20", "10");
        var rollback = Entry(TransactionAuditOutcome.RollbackSucceeded, start.AddMinutes(1), "10", "20");
        var latestApply = Entry(TransactionAuditOutcome.ApplySucceeded, start.AddMinutes(2), "20", "15");

        Assert.Equal(latestApply.Id,
            TransactionAuditStore.FindLatestReversibleApply([oldApply, rollback, latestApply])?.Id);
        Assert.Null(TransactionAuditStore.FindLatestReversibleApply([oldApply, rollback]));
    }

    [Fact]
    public void TemporaryCapLookupSelectsItsPendingApplyEvenWithNewerChangesAndHidesItAfterUndo()
    {
        var start = DateTimeOffset.Parse("2026-09-26T10:00:00Z");
        var original = Entry(TransactionAuditOutcome.ApplyPending, start, "20", "10");
        var cap = original with { Changes = [original.Changes[0] with { Source = ChangeSource.TemporaryGameLimit }] };
        var other = Entry(TransactionAuditOutcome.ApplySucceeded, start.AddMinutes(1), "10", "15");
        var rollback = Entry(TransactionAuditOutcome.RollbackSucceeded, start.AddMinutes(2), "10", "20")
            with
        {
            UndoOf = cap.Id
        };

        static bool IsTemporaryCap(TransactionAuditEntry entry) => entry.Changes is [var change]
            && change.Source == ChangeSource.TemporaryGameLimit;

        Assert.Equal(cap.Id, TransactionAuditStore.FindLatestReversibleApply([other, cap], IsTemporaryCap)?.Id);
        Assert.Null(TransactionAuditStore.FindLatestReversibleApply([other, cap, rollback], IsTemporaryCap));
    }

    private static TransactionAuditEntry Entry(
        TransactionAuditOutcome outcome, DateTimeOffset time, string before, string after) => new(
        2, Guid.NewGuid(), time, outcome, Guid.NewGuid(),
        [new("mmcss.system-responsiveness", null,
            new(true, before), new(true, after), ChangeSource.Manual)], null);

    private static ApplyResult Result(bool success)
    {
        var definition = SettingCatalog.Get("mmcss.system-responsiveness");
        var change = new PlannedChange(
            definition,
            definition.ResolveAddress(null),
            new StoredSettingValue(true, "20"),
            new StoredSettingValue(true, "10"),
            ChangeSource.Manual);
        var snapshot = new SettingSnapshot(Guid.NewGuid(), DateTimeOffset.Now, [change], success);
        return new ApplyResult(success, snapshot, success ? null : "apply failed", []);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }
}
