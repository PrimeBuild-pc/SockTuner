using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

/// <summary>What a re-measurement says about the change that was applied between the two runs.</summary>
public enum ApplyOutcome
{
    /// <summary>At least one metric improved beyond the noise floor, and none got worse beyond it.</summary>
    Improved,

    /// <summary>Everything moved by less than the measurement can resolve.</summary>
    NoMeasurableChange,

    /// <summary>Something got worse beyond the noise floor. Rolling back is on the table.</summary>
    Worse,

    /// <summary>Better in one place and worse in another: a trade, not a win.</summary>
    Mixed,

    /// <summary>The two runs cannot be compared, so nothing can be concluded.</summary>
    NotComparable
}

/// <summary>One metric, before and after, and whether the difference means anything.</summary>
public sealed record VerifiedMetric(
    string Name,
    double? Before,
    double? After,
    double NoiseFloor,
    string Unit)
{
    public (double Min, double Max)? BeforeRange { get; init; }
    public (double Min, double Max)? AfterRange { get; init; }

    public double? Delta => Before is { } before && After is { } after ? after - before : null;

    /// <summary>True when the movement is larger than what this measurement can resolve.</summary>
    public bool IsSignificant => Delta is { } delta && Math.Abs(delta) > NoiseFloor && !RangesOverlap;

    private bool RangesOverlap => BeforeRange is { } before && AfterRange is { } after
        && before.Min <= after.Max && after.Min <= before.Max;

    /// <summary>Lower is better for every metric this analyzer handles.</summary>
    public bool Improved => IsSignificant && Delta < 0;

    public bool Worsened => IsSignificant && Delta > 0;

    public string Display => (Before, After) switch
    {
        (null, _) or (_, null) => $"{Name}: not measured in both runs",
        var (before, after) when BeforeRange is { } left && AfterRange is { } right =>
            $"{before:0.0} [{left.Min:0.0}–{left.Max:0.0}] → {after:0.0} [{right.Min:0.0}–{right.Max:0.0}] {Unit}"
            + (IsSignificant ? $" ({Delta:+0.0;-0.0} {Unit})" : $" (threshold {NoiseFloor:0.0} {Unit})"),
        var (before, after) => $"{Name}: {before:0.0} → {after:0.0} {Unit} "
            + (IsSignificant
                ? $"({Delta:+0.0;-0.0} {Unit})"
                : $"(±{Math.Abs(Delta!.Value):0.0} {Unit}, within the ±{NoiseFloor:0.0} this run can resolve)")
    };

    public string VerdictBadge => !IsSignificant
        ? $"{Badges.Unknown} {(BeforeRange.HasValue ? "Inconclusive" : "No change")}"
        : Improved ? $"{Badges.Good} Better" : $"{Badges.Bad} Worse";
}

/// <summary>The whole answer to "did that help?".</summary>
public sealed record ApplyVerification(
    ApplyOutcome Outcome,
    string Headline,
    string Detail,
    IReadOnlyList<VerifiedMetric> Metrics)
{
    /// <summary>Whether the app should put rolling back in front of the user.</summary>
    public bool SuggestsRollback => Outcome is ApplyOutcome.Worse;
}

/// <summary>
/// Answers the question this app exists to answer: did the change help?
/// </summary>
/// <remarks>
/// <para>
/// Every tuning tool tells you what it changed. Almost none tell you whether it worked, which is
/// how a folklore setting survives for fifteen years. The comparison itself already existed here;
/// what it lacked was a noise floor, so a 0.3 ms difference between two runs read as an
/// improvement when it was the same measurement twice.
/// </para>
/// <para>
/// The floor is derived, not chosen. Windows reports an ICMP round trip in whole milliseconds, so
/// anything under 1 ms is below the instrument regardless of how many samples were taken; and a
/// path that already swings by its own jitter between packets will swing by about that much
/// between runs. The floor is therefore the larger of the two, per metric. Loss is treated
/// differently: it is counted, not timed, so the floor is the smallest loss a single lost packet
/// would represent in the baseline run.
/// </para>
/// <para>
/// A result that is better in one place and worse in another is reported as a trade rather than
/// resolved into a single winner. Deciding which of latency and jitter matters more is the user's
/// call, and flattening it would be exactly the flattery the rest of this app avoids.
/// </para>
/// </remarks>
public static class ApplyVerificationAnalyzer
{
    /// <summary>Windows times an ICMP round trip to the millisecond, so less than one means nothing.</summary>
    public const double IcmpResolutionMs = 1.0;
    internal const int RequiredRuns = 3;

    internal static bool IsComparableRepeat(GamingDiagnosticReport baseline, GamingDiagnosticReport repeat) =>
        Verify(baseline, repeat).Outcome != ApplyOutcome.NotComparable && baseline.Game == repeat.Game;

    internal static ApplyVerification CompareRepeated(
        IReadOnlyList<GamingDiagnosticReport> before, IReadOnlyList<GamingDiagnosticReport> after)
    {
        if (before.Count < RequiredRuns || after.Count < RequiredRuns
            || before.Concat(after).Any(report => !IsComparableRepeat(before[0], report)))
            return new(ApplyOutcome.NotComparable, "Insufficient comparable runs",
                "Each side needs three completed runs with the same target, adapter, profile, load and confirmed conditions.", []);

        return CompareProbes(
            before.Select(report => report.GameTarget).ToArray(), after.Select(report => report.GameTarget).ToArray());
    }

    /// <summary>The repeated-run rule on bare probes: ranges apart and a median difference above floor and spread.</summary>
    internal static ApplyVerification CompareProbes(
        IReadOnlyList<ProbeStatistics> baseline, IReadOnlyList<ProbeStatistics> changed)
    {
        if (baseline.Count < RequiredRuns || changed.Count < RequiredRuns
            || baseline.Concat(changed).Any(probe => probe.Received < 10))
            return new(ApplyOutcome.NotComparable, "Insufficient comparable runs",
                "Each run needs at least ten replies.", []);

        var combined = baseline.Concat(changed).ToArray();
        var timingFloor = Math.Max(IcmpResolutionMs, combined.Max(probe => probe.WindowedJitterMs ?? probe.JitterMs ?? 0));
        var metrics = new VerifiedMetric[]
        {
            Metric("Median round trip", probe => probe.MedianMs, timingFloor, "ms"),
            Metric("95th percentile", probe => probe.P95Ms, timingFloor, "ms"),
            Metric("Jitter", probe => probe.JitterMs, timingFloor, "ms"),
            Metric("No reply", probe => probe.LossPercent, combined.Max(LossFloor), "%")
        };
        var result = FromMetrics(metrics);
        const string explanation = "Each row shows the median and observed range. A difference must exceed the measurement floor and the spread within each group. The two ranges must stay apart.";
        return result with
        {
            Headline = result.Outcome switch
            {
                ApplyOutcome.Improved => "Measured improvement",
                ApplyOutcome.Worse => "Measured regression",
                ApplyOutcome.Mixed => "Mixed results",
                _ => "Inconclusive"
            },
            Detail = explanation
        };

        VerifiedMetric Metric(string name, Func<ProbeStatistics, double?> select, double floor, string unit)
        {
            var left = baseline.Select(select).OfType<double>().Order().ToArray();
            var right = changed.Select(select).OfType<double>().Order().ToArray();
            if (left.Length != baseline.Count || right.Length != changed.Count)
                return new(name, null, null, floor, unit);
            return new(name, Median(left), Median(right), Math.Max(floor, Math.Max(left[^1] - left[0], right[^1] - right[0])), unit)
            {
                BeforeRange = (left[0], left[^1]),
                AfterRange = (right[0], right[^1])
            };
        }

        static double Median(double[] values) => (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
    }

    public static ApplyVerification Verify(GamingDiagnosticReport baseline, GamingDiagnosticReport after)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(after);

        if (!DiagnosticComparisonService.SameParameters(baseline, after))
        {
            return new(
                ApplyOutcome.NotComparable,
                "These two runs cannot be compared",
                "The resolved targets, adapter, local address, gateway, link speed, Wi-Fi association, profile, load condition and TCP port must match. A difference "
                + "between runs with different parameters is a difference in the parameters.",
                []);
        }

        var before = baseline.GameTarget;
        var now = after.GameTarget;
        var adapterId = baseline.Interface?.AdapterId;
        if (before.Received < 10 || now.Received < 10 || before.MedianMs is null || now.MedianMs is null
            || string.IsNullOrWhiteSpace(adapterId) || adapterId.StartsWith('[') || after.Interface?.ConditionsConfirmed != true)
            return new(ApplyOutcome.NotComparable, "Insufficient data to demonstrate a difference",
                "At least ten endpoint replies in each run, a recorded adapter identity and confirmation of the same external conditions are required. Legacy reports without interface context need a new baseline. ICMP silence is not evidence of either improvement or no change.", []);
        var timingFloor = Math.Max(IcmpResolutionMs, Math.Max(
            before.WindowedJitterMs ?? before.JitterMs ?? IcmpResolutionMs,
            now.WindowedJitterMs ?? now.JitterMs ?? IcmpResolutionMs));

        var metrics = new List<VerifiedMetric>
        {
            new("Median round trip", before.MedianMs, now.MedianMs, timingFloor, "ms"),
            new("95th percentile", before.P95Ms, now.P95Ms, timingFloor, "ms"),
            new("Jitter", before.JitterMs, now.JitterMs, timingFloor, "ms"),
            new("No reply", before.LossPercent, now.LossPercent, LossFloor(before), "%")
        };

        return FromMetrics(metrics);
    }

    internal static ApplyVerification FromMetrics(IReadOnlyList<VerifiedMetric> metrics)
    {
        var improved = metrics.Where(metric => metric.Improved).ToArray();
        var worsened = metrics.Where(metric => metric.Worsened).ToArray();

        return (improved.Length, worsened.Length) switch
        {
            (0, 0) => new(
                ApplyOutcome.NoMeasurableChange,
                "No measurable difference",
                "Every metric moved by less than this measurement can resolve. That is not proof the change "
                + "did nothing — it is proof this path cannot tell, which is the honest answer and a good "
                + "reason not to keep a change that costs something.",
                metrics),
            ( > 0, 0) => new(
                ApplyOutcome.Improved,
                $"Better: {Name(improved)}",
                $"{Sentence(improved, "improved")} Nothing measured got worse beyond the noise floor. "
                + "Re-run it once more before believing it: one pair of runs is one pair of runs.",
                metrics),
            (0, > 0) => new(
                ApplyOutcome.Worse,
                $"Worse: {Name(worsened)}",
                $"{Sentence(worsened, "got worse")} The audit history holds the exact values from before "
                + "the change, so rolling back restores them.",
                metrics),
            _ => new(
                ApplyOutcome.Mixed,
                "A trade, not a win",
                $"{Sentence(improved, "improved")} {Sentence(worsened, "got worse")} "
                + "Which of those matters more depends on what you are playing, so this is left as a choice "
                + "rather than resolved into a single verdict.",
                metrics)
        };
    }

    /// <summary>
    /// The smallest loss one packet represents in the baseline run. Below that, a difference in
    /// loss percentage is a difference of nothing.
    /// </summary>
    private static double LossFloor(ProbeStatistics baseline) =>
        baseline.Sent > 0 ? 100d / baseline.Sent : 100d;

    private static string Name(IReadOnlyList<VerifiedMetric> metrics) =>
        string.Join(", ", metrics.Select(metric => metric.Name.ToLowerInvariant()));

    private static string Sentence(IReadOnlyList<VerifiedMetric> metrics, string verb) =>
        metrics.Count == 0
            ? string.Empty
            : string.Join(" ", metrics.Select(metric =>
                $"{metric.Name} {verb} by {Math.Abs(metric.Delta!.Value):0.0} {metric.Unit} "
                + $"({metric.Before:0.0} → {metric.After:0.0})."));
}
