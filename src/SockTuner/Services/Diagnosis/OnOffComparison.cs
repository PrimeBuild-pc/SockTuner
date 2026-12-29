using System.IO;
using SockTuner.Models;
using SockTuner.Persistence;

namespace SockTuner.Services.Diagnosis;

public sealed record OnOffCandidate(AdapterSettingCapability Capability, string Value);

public sealed record OnOffSample(ProbeStatistics Gateway, ProbeStatistics Reference);

/// <summary>What one setting did. Numbers only: no target, address or name of the machine.</summary>
public sealed record OnOffResult(
    Guid AdapterId,
    string DriverVersion,
    string Keyword,
    string TestedValue,
    string TestedLabel,
    ApplyOutcome Outcome,
    bool Kept,
    IReadOnlyList<VerifiedMetric> Gateway,
    IReadOnlyList<VerifiedMetric> Reference);

public enum OnOffRestore { NothingPending, Restored, Postponed }

/// <summary>
/// Flips one setting at a time through the transaction engine, alternating the original and the
/// tested value, and keeps the change only when the improvement repeats.
/// </summary>
public sealed class OnOffComparison(
    Func<ElevatedWorkerRequest, CancellationToken, Task<ElevatedWorkerResponse>> execute,
    ISettingStore reader,
    SettingSpecificationResolver resolve,
    Func<CancellationToken, Task<OnOffSample>> measure,
    Func<string?> runningGame,
    OnOffTestStore files)
{
    // Only Microsoft-standardised keywords, each with the value NDIS documents as the low-latency
    // side. This is all an uncatalogued adapter may get, so vendor keywords never join this list.
    private static readonly (string Keyword, string Value)[] Standard =
    [
        ("*EEE", "0"), ("*InterruptModeration", "0"), ("*SelectiveSuspend", "0"), ("*IdleRestriction", "1"),
        ("*LsoV2IPv4", "0"), ("*LsoV2IPv6", "0"), ("*RscIPv4", "0"), ("*RscIPv6", "0")
    ];

    public static IReadOnlyList<OnOffCandidate> Candidates(
        IEnumerable<AdapterSettingCapability> capabilities, Guid adapterId) =>
        capabilities.Where(capability => capability.AdapterId == adapterId && capability.CanWrite)
            .SelectMany(capability => Standard
                .Where(entry => string.Equals(entry.Keyword, capability.Keyword, StringComparison.OrdinalIgnoreCase)
                    && capability.CurrentValue != entry.Value
                    && capability.Choices.Any(choice => choice.RegistryValue == entry.Value
                        && !string.IsNullOrWhiteSpace(choice.DisplayValue)))
                .Select(entry => new OnOffCandidate(capability, entry.Value)))
            .ToArray();

    /// <summary>The caller asks for consent once, before this.</summary>
    public async Task<IReadOnlyList<OnOffResult>> RunAsync(
        IReadOnlyList<OnOffCandidate> candidates,
        string driverVersion,
        Action<OnOffCandidate, int>? progress,
        CancellationToken cancellationToken)
    {
        EnsureNoGame();
        if (files.LoadJournal() is not null)
            throw new InvalidOperationException(Loc.T("An earlier test still has a setting to restore."));

        var results = new List<OnOffResult>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settingId = candidate.Capability.SettingId;
            var target = candidate.Capability.AdapterId.ToString();
            var current = await reader.ReadAsync(resolve(settingId, target).ResolveAddress(target), cancellationToken);
            if (!current.Exists || current.Value == candidate.Value) continue;

            var journal = new OnOffJournal(candidate.Capability.AdapterId, settingId, current.Value, candidate.Value);
            files.SaveJournal(journal);
            Guid? applied = null;
            try
            {
                var original = new List<OnOffSample>();
                var tested = new List<OnOffSample>();
                for (var round = 1; round <= ApplyVerificationAnalyzer.RequiredRuns; round++)
                {
                    progress?.Invoke(candidate, round);
                    original.Add(await MeasureAsync(cancellationToken));
                    applied = await SetAsync(journal, cancellationToken);
                    tested.Add(await MeasureAsync(cancellationToken));
                    await RestoreAsync(journal, applied, cancellationToken);
                    applied = null;
                }

                var gateway = ApplyVerificationAnalyzer.CompareProbes(
                    original.Select(sample => sample.Gateway).ToArray(), tested.Select(sample => sample.Gateway).ToArray());
                var reference = ApplyVerificationAnalyzer.CompareProbes(
                    original.Select(sample => sample.Reference).ToArray(), tested.Select(sample => sample.Reference).ToArray());
                var outcome = Combine(gateway.Outcome, reference.Outcome);
                var kept = outcome == ApplyOutcome.Improved;
                if (kept) await SetAsync(journal, cancellationToken);

                var result = new OnOffResult(candidate.Capability.AdapterId, driverVersion, candidate.Capability.Keyword,
                    candidate.Value, candidate.Capability.DisplayFor(candidate.Value), outcome, kept,
                    gateway.Metrics, reference.Metrics);
                files.SaveResult(result);
                files.ClearJournal();
                results.Add(result);
            }
            catch
            {
                // Put it back now if that is possible; otherwise the journal does it at the next start.
                try { await RecoverAsync(applied, CancellationToken.None); }
                catch (Exception exception) when (exception is InvalidOperationException or IOException
                    or ElevatedWorkerDeclinedException or TimeoutException or OperationCanceledException)
                { }
                throw;
            }
        }

        return results;
    }

    /// <summary>Puts back what an interrupted test left changed. Called at start, and after a failure.</summary>
    public Task<OnOffRestore> RecoverAsync(CancellationToken cancellationToken) => RecoverAsync(null, cancellationToken);

    private async Task<OnOffRestore> RecoverAsync(Guid? applied, CancellationToken cancellationToken)
    {
        if (files.LoadJournal() is not { } journal) return OnOffRestore.NothingPending;
        if (runningGame() is not null) return OnOffRestore.Postponed;

        var target = journal.AdapterId.ToString();
        var current = await reader.ReadAsync(resolve(journal.SettingId, target).ResolveAddress(target), cancellationToken);
        // Anything but the tested value is either already restored or someone else's later choice.
        var restoring = current == new StoredSettingValue(true, journal.Tested);
        if (restoring) await RestoreAsync(journal, applied, cancellationToken);
        files.ClearJournal();
        return restoring ? OnOffRestore.Restored : OnOffRestore.NothingPending;
    }

    private Task<Guid?> SetAsync(OnOffJournal journal, CancellationToken cancellationToken) =>
        WriteAsync(journal, journal.Original, journal.Tested, WorkerOperationKind.Apply,
            ChangeSource.ExperimentalProfile, null, cancellationToken);

    private Task RestoreAsync(OnOffJournal journal, Guid? applied, CancellationToken cancellationToken) =>
        WriteAsync(journal, journal.Tested, journal.Original, WorkerOperationKind.Rollback,
            ChangeSource.Recovery, applied, cancellationToken);

    private async Task<Guid?> WriteAsync(OnOffJournal journal, string expected, string desired,
        WorkerOperationKind operation, ChangeSource source, Guid? undoOf, CancellationToken cancellationToken)
    {
        EnsureNoGame();
        cancellationToken.ThrowIfCancellationRequested();
        // The audit records the adapter as the setting addresses it, and an undo must name it the same way.
        var adapter = journal.AdapterId.ToString();
        var address = resolve(journal.SettingId, adapter).ResolveAddress(adapter);
        // Once sent, a write is followed to its answer: abandoning it would leave its result unknown.
        var response = await execute(new(ElevatedWorker.SchemaVersion, Guid.NewGuid(), operation,
            [new(journal.SettingId, address.TargetId!, new(true, expected), new(true, desired), source)],
            undoOf), CancellationToken.None);
        return response.Success ? response.AppliedTransactionId : throw new InvalidOperationException(response.Status);
    }

    private async Task<OnOffSample> MeasureAsync(CancellationToken cancellationToken)
    {
        var sample = await measure(cancellationToken);
        return sample.Gateway.Received >= 10
            ? sample
            : throw new IOException(Loc.T("The router stopped replying, so the test was stopped."));
    }

    private void EnsureNoGame()
    {
        if (runningGame() is { } game)
            throw new InvalidOperationException(Loc.F($"{game} is running. Nothing is changed while a game is open."));
    }

    private static ApplyOutcome Combine(ApplyOutcome gateway, ApplyOutcome reference)
    {
        ApplyOutcome[] both = [gateway, reference];
        if (both.Contains(ApplyOutcome.NotComparable)) return ApplyOutcome.NotComparable;
        var better = both.Contains(ApplyOutcome.Improved);
        var worse = both.Contains(ApplyOutcome.Worse);
        if (both.Contains(ApplyOutcome.Mixed) || (better && worse)) return ApplyOutcome.Mixed;
        return better ? ApplyOutcome.Improved : worse ? ApplyOutcome.Worse : ApplyOutcome.NoMeasurableChange;
    }
}
