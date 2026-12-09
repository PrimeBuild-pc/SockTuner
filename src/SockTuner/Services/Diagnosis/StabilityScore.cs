using SockTuner.Models;

namespace SockTuner.Services.Diagnosis;

/// <summary>
/// The Home page's "stability": the share of consecutive replies whose round trips differ by no more
/// than the game's comfortable jitter budget (half a tick, capped; see <see cref="GameProfile"/>).
/// One number a player can read, with the definition behind it rather than a made-up score.
/// </summary>
public static class StabilityScore
{
    /// <summary>
    /// Percent of adjacent successful replies within <paramref name="budgetMs"/> of each other. A lost
    /// probe breaks the pair rather than bridging it: loss is reported on its own. Null below two
    /// adjacent replies, when there is nothing to judge.
    /// </summary>
    public static double? WithinBudgetPercent(IReadOnlyList<ProbeSample> samples, double budgetMs)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var pairs = 0;
        var within = 0;
        for (var i = 1; i < samples.Count; i++)
        {
            if (samples[i - 1].RoundTripTimeMs is not { } previous || samples[i].RoundTripTimeMs is not { } current) continue;
            pairs++;
            if (Math.Abs(current - previous) <= budgetMs) within++;
        }

        return pairs == 0 ? null : 100d * within / pairs;
    }
}
