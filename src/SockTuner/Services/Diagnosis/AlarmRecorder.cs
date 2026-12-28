using System.Globalization;
using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Services.Diagnosis;

/// <summary>A link that negotiated a different speed, or dropped (0), between two readings.</summary>
public sealed record LinkSpeedChange(DateTimeOffset At, string AdapterName, long Before, long After);

/// <summary>
/// What the machine was doing around one alarm. <see cref="Apps"/> is null when per-app traffic was
/// not being captured, which is not the same as an empty list: nothing used the network.
/// </summary>
public sealed record AlarmEvidence(
    DateTimeOffset From,
    DateTimeOffset To,
    IReadOnlyList<AppTrafficSample>? Apps,
    IReadOnlyList<AdapterCounterDelta> AdapterIssues,
    IReadOnlyList<LinkSpeedChange> SpeedChanges,
    int LostEvents = 0)
{
    public string Describe(string alert)
    {
        var lines = new List<string> { alert };
        if (Apps is null)
            lines.Add(Loc.T("App traffic was not recorded."));
        else if (Apps.Count == 0)
            lines.Add(Loc.T("No app used the network at that moment."));
        else
            lines.AddRange(Apps.Select(app =>
                Loc.F($"{app.Name}: {app.DownloadMbps:0.0} Mbps down, {app.UploadMbps:0.0} Mbps up")));
        if (LostEvents > 0)
            lines.Add(Loc.F($"Windows dropped {LostEvents} trace events during the measurement, so the real figures may be higher."));

        if (AdapterIssues.Count == 0)
            lines.Add(Loc.T("No new adapter errors or discards."));
        else
            lines.AddRange(AdapterIssues.Select(issue => Loc.F(
                $"{issue.AdapterName}: receive errors {Count(issue.ReceiveErrors)}, receive discards {Count(issue.ReceiveDiscards)}, send errors {Count(issue.SendErrors)}, send discards {Count(issue.SendDiscards)}")));

        lines.AddRange(SpeedChanges.Select(change =>
            Loc.F($"{change.AdapterName}: link speed went from {Speed(change.Before)} to {Speed(change.After)} at {change.At:T}")));
        return string.Join(Environment.NewLine, lines);
    }

    private static string Count(long? value) => value?.ToString(CultureInfo.CurrentCulture) ?? "?";

    private static string Speed(long bitsPerSecond) => bitsPerSecond <= 0
        ? Loc.T("disconnected")
        : string.Create(CultureInfo.CurrentCulture, $"{bitsPerSecond / 1_000_000d:0.#} Mbps");
}

/// <summary>
/// Keeps one monitor run's per-second app totals and adapter readings in memory, so an alarm can be
/// explained with what happened before it was raised. App names and totals only; nothing is saved.
/// </summary>
/// <remarks>Bounded by the monitor itself: one entry per second for at most an hour.</remarks>
public sealed class AlarmRecorder
{
    private const int MaximumApps = 5;

    private readonly List<(DateTimeOffset At, IReadOnlyList<AppTrafficSample> Apps, int Lost)> _traffic = [];
    private readonly List<(DateTimeOffset At, IReadOnlyList<AdapterCounterSample> Adapters)> _readings = [];

    /// <summary>Adds the totals of the capture interval that ended at <paramref name="at"/>.</summary>
    public void AddTraffic(DateTimeOffset at, IReadOnlyList<AppTrafficSample> apps, int lostEvents = 0) =>
        _traffic.Add((at, apps, lostEvents));

    public void AddReading(DateTimeOffset at, IReadOnlyList<AdapterCounterSample> adapters) => _readings.Add((at, adapters));

    public AlarmEvidence Around(DateTimeOffset from, DateTimeOffset to)
    {
        // Intervals carry their own length, so one that only partly overlaps still counts whole.
        var buckets = _traffic
            .Where(bucket => bucket.At > from && bucket.At.AddSeconds(-Length(bucket.Apps)) < to)
            .ToArray();
        IReadOnlyList<AppTrafficSample>? apps = null;
        if (buckets.Length > 0)
        {
            var seconds = buckets.Sum(bucket => Length(bucket.Apps));
            apps = [.. AppTrafficSample.ByApp(buckets.SelectMany(bucket => bucket.Apps))
                .Take(MaximumApps).Select(app => app with { Seconds = seconds })];
        }

        // The last reading before the window is the baseline the deltas are measured from.
        var first = Math.Max(0, _readings.FindLastIndex(reading => reading.At <= from));
        var window = _readings.Skip(first).Where(reading => reading.At <= to).ToArray();
        var lost = buckets.Sum(bucket => bucket.Lost);
        if (window.Length == 0) return new(from, to, apps, [], [], lost);

        var issues = AdapterCounterDeltaCalculator.Calculate(window[0].Adapters, window[^1].Adapters)
            .Where(delta => new[] { delta.ReceiveErrors, delta.ReceiveDiscards, delta.SendErrors, delta.SendDiscards }
                .Any(value => value != 0))
            .ToArray();

        var changes = new List<LinkSpeedChange>();
        for (var index = 1; index < window.Length; index++)
        {
            foreach (var now in window[index].Adapters)
            {
                var before = window[index - 1].Adapters.FirstOrDefault(item => item.AdapterId == now.AdapterId);
                if (before?.LinkSpeed is { } old && now.LinkSpeed is { } current && old != current)
                    changes.Add(new(window[index].At, now.AdapterName, old, current));
            }
        }

        return new(from, to, apps, issues, changes, lost);
    }

    // An interval in which nothing used the network carries no sample to read its length from.
    private static double Length(IReadOnlyList<AppTrafficSample> apps) => apps.Count > 0 ? apps[0].Seconds : 1;
}
