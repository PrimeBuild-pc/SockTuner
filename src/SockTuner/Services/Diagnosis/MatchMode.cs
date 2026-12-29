using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

/// <summary>What match mode reads from the machine, so the flow can be tested without a game.</summary>
public sealed record MatchModeSources(
    Func<RunningGame?> Running,
    Func<RunningGame, CancellationToken, Task<MatchTarget?>> Find,
    Func<MatchTarget, CancellationToken, Task<MatchEvidence>> Record,
    Func<TimeSpan, CancellationToken, Task> Wait);

public enum MatchPhase { WaitingForGame, WaitingForMatch, Recording }

public enum MatchOutcome { ICanFix, YouChange, NotYourSide, NothingToChange, NotKnownYet }

public enum KeptVerdict { Confirmed, Watching, SuggestUndo }

/// <summary>How a later match compares with the one a change was kept on, in troubled seconds per minute.</summary>
public sealed record KeptFollowUp(MatchRecord Changed, KeptVerdict Verdict, double Before, double Now);

/// <summary>Wait for the picked game, find its server, record until the game closes.</summary>
public static class MatchMode
{
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);

    /// <param name="stop">The user stopping. A recording in progress still returns what it has.</param>
    /// <returns>Null when stopped before any match was found.</returns>
    public static async Task<MatchEvidence?> RunAsync(
        MatchModeSources sources, Action<MatchPhase, MatchTarget?> report, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                report(MatchPhase.WaitingForGame, null);
                RunningGame? running;
                while ((running = sources.Running()) is null) await sources.Wait(Poll, stop);

                report(MatchPhase.WaitingForMatch, null);
                MatchTarget? target = null;
                while (target is null && sources.Running()?.ProcessId == running.ProcessId)
                {
                    target = await sources.Find(running, stop);
                    if (target is null) await sources.Wait(Poll, stop);
                }

                // The game closed before a match: wait for it to start again.
                if (target is null) continue;

                report(MatchPhase.Recording, target);
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var recording = sources.Record(target, ended.Token);
                while (!recording.IsCompleted && !ended.IsCancellationRequested)
                {
                    if (sources.Running()?.ProcessId != target.ProcessId) await ended.CancelAsync();
                    else await Task.WhenAny(recording, sources.Wait(Poll, ended.Token));
                }

                return await recording;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <param name="canTest">Whether there is still a setting SockTuner can compare on and off.</param>
    public static MatchOutcome Classify(MatchConclusion conclusion, bool canTest) => conclusion switch
    {
        { Settle: MatchSettle.MoreMatches } => MatchOutcome.NotKnownYet,
        { Cause: MatchCause.None } => MatchOutcome.NothingToChange,
        { Cause: MatchCause.NotEnoughData or MatchCause.Unlocated } => MatchOutcome.NotKnownYet,
        { Cause: MatchCause.AccessLine or MatchCause.RouteOrServer or MatchCause.BeyondRouter } => MatchOutcome.NotYourSide,
        { Cause: MatchCause.LocalLink or MatchCause.WifiPeriodic } when canTest => MatchOutcome.ICanFix,
        _ => MatchOutcome.YouChange
    };

    /// <summary>Median delay the kept settings removed, at the router or the reference, whichever gained more.</summary>
    public static double? RemovedMs(IReadOnlyList<OnOffResult> results)
    {
        if (results.Count == 0) return null;
        static double Gain(IEnumerable<VerifiedMetric> metrics) =>
            metrics.FirstOrDefault(metric => metric.Name == "Median round trip") is { Before: { } before, After: { } after }
                ? Math.Max(0, before - after)
                : 0;
        return results.Where(result => result.Kept).Sum(result => Math.Max(Gain(result.Gateway), Gain(result.Reference)));
    }

    private static int LocalEvents(MatchRecord record) => record.Analysis.Conclusions
        .Where(conclusion => conclusion.Cause is MatchCause.LocalLink or MatchCause.WifiPeriodic)
        .Sum(conclusion => conclusion.Figures.Events);

    /// <summary>Null when no earlier change was kept, or this match is too short to say anything.</summary>
    public static KeptFollowUp? FollowUp(MatchRecord latest, IEnumerable<MatchRecord> history)
    {
        if (latest.Analysis.Conclusions.Any(conclusion => conclusion.Cause == MatchCause.NotEnoughData)) return null;
        var changed = history.Where(record => record.Id != latest.Id && record.GameId == latest.GameId
                && record.OverWifi == latest.OverWifi && record.Kept is { Count: > 0 } && record.Started < latest.Started)
            .MaxBy(record => record.Started);
        if (changed is null) return null;

        double PerMinute(MatchRecord record) => LocalEvents(record) / Math.Max(1, record.Duration.TotalMinutes);
        var (before, now) = (PerMinute(changed), PerMinute(latest));
        var verdict = now == 0 || now <= before / 2 ? KeptVerdict.Confirmed
            : LocalEvents(latest) >= MatchAnalyzer.MinimumEvents && now >= before ? KeptVerdict.SuggestUndo
            : KeptVerdict.Watching;
        return new(changed, verdict, before, now);
    }
}
