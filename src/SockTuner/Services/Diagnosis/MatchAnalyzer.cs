using SockTuner.Models;
using SockTuner.Services.Collection;

namespace SockTuner.Services.Diagnosis;

/// <summary>
/// Turns one match's evidence into conclusions. It measures nothing: every statement comes from what
/// is in <see cref="MatchEvidence"/>, and what is not there lowers the certainty instead of being assumed.
/// </summary>
/// <remarks>
/// The unit is a second of trouble. Each one is placed where it first shows along the path: at the
/// router, between the router and the next hop outward, or only towards the game. For a UDP game whose
/// packets were watched, only their gaps say the game had trouble: many servers limit or drop pings
/// without the match noticing.
/// </remarks>
public static class MatchAnalyzer
{
    public static readonly TimeSpan MinimumDuration = TimeSpan.FromMinutes(10);

    /// <summary>Fewer seconds of trouble than this in one match is a rare event.</summary>
    public const int MinimumEvents = 3;

    /// <summary>Matches a rare cause has to show up in before it is called likely.</summary>
    public const int MatchesForRareEvents = 3;

    /// <summary>A process moving at least this much, both ways together, is transferring something.</summary>
    private const double HeavyMbps = 2;

    // Waits of three updates went unnoticed in a real match at 30 Hz.
    private const double GapTicks = 5;

    // Signals carry their own timestamps; this is how far apart two may be and still be one event.
    private static readonly TimeSpan Alignment = TimeSpan.FromSeconds(1.5);

    /// <summary>A hop slow at this many of the troubled seconds must be this unlikely to be chance.</summary>
    private const double Chance = 0.01;

    private enum Place { Local, Access, Game, Beyond, Unlocated }

    private sealed record Trouble(int Index, DateTimeOffset At, Place Place, bool Confirmed);

    /// <param name="comparisonMs">What an on/off comparison removed, when one was run.</param>
    public static MatchAnalysis Analyze(MatchEvidence evidence, double? comparisonMs = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var profile = evidence.Target.Game.Profile;
        var ticks = evidence.Ticks;
        var gateway = ProbedPath.From(ticks, tick => tick.GatewayMs, evidence.Target.Gateway is not null, profile);
        var hop = ProbedPath.From(ticks, tick => tick.HopMs, evidence.Hop is not null, profile);
        var server = ProbedPath.From(ticks, tick => tick.ServerMs, true, profile);

        var limits = new List<MatchLimit>();
        if (gateway is null) limits.Add(MatchLimit.GatewaySilent);
        if (hop is null) limits.Add(MatchLimit.HopSilent);
        if (server is null) limits.Add(MatchLimit.ServerSilent);
        if (evidence.FlowGaps is null) limits.Add(MatchLimit.GameFlowNotWatched);
        if (evidence.Traffic is null) limits.Add(MatchLimit.TrafficNotWatched);

        var troubles = Locate(evidence, gateway, hop, server);
        var minutes = evidence.Duration.TotalMinutes;
        var recoverable = new RecoverableDelay(
            gateway?.Statistics.MedianMs, UnderLoad(evidence), comparisonMs);
        var grade = server is null ? PlayabilityGrade.Unmeasured : PlayabilityAnalyzer.Judge(server.Statistics, profile).Grade;

        MatchAnalysis Result(IReadOnlyList<MatchConclusion> conclusions) => new(
            conclusions, limits, gateway?.Stats(), hop?.Stats(), server?.Stats(), grade, recoverable);

        if (evidence.Duration < MinimumDuration || ticks.Count < MinimumDuration.TotalSeconds / 2)
            return Result([Conclude(MatchCause.NotEnoughData, NetworkSegment.Unknown, MatchCertainty.NotKnown,
                new MatchFigures(minutes), MatchSettle.LongerMatch)]);

        var conclusions = new List<MatchConclusion>();
        if (Program(evidence, troubles, minutes) is { } program) conclusions.Add(program);
        foreach (var group in troubles.GroupBy(trouble => trouble.Place).OrderByDescending(group => group.Count()))
            conclusions.Add(AtPlace(evidence, group.Key, [.. group], gateway, hop, server, minutes));

        if (conclusions.Count == 0)
        {
            // Silence is not health: without the router or anything showing the game, nothing is cleared.
            var settle = gateway is null ? MatchSettle.RouterThatAnswers
                : server is null && evidence.FlowGaps is null ? MatchSettle.ServerSignal
                : MatchSettle.Nothing;
            conclusions.Add(Conclude(
                settle == MatchSettle.Nothing ? MatchCause.None : MatchCause.Unlocated,
                NetworkSegment.Unknown,
                settle != MatchSettle.Nothing ? MatchCertainty.NotKnown
                    : limits.Contains(MatchLimit.ServerSilent) || limits.Contains(MatchLimit.GameFlowNotWatched)
                        && string.Equals(evidence.Target.Game.Protocol, "UDP", StringComparison.OrdinalIgnoreCase)
                        ? MatchCertainty.Likely : MatchCertainty.Proven,
                new MatchFigures(minutes), settle));
        }

        return Result(conclusions);

        MatchConclusion Conclude(MatchCause cause, NetworkSegment segment, MatchCertainty certainty,
            MatchFigures figures, MatchSettle settle) =>
            Conclusion(cause, segment, certainty, figures, settle, evidence.Target.OverWifi);
    }

    /// <summary>
    /// Raises a rare cause to likely once it has shown up in enough matches of the same game. Records
    /// of other games and of causes that were already concluded are left as they are.
    /// </summary>
    public static IReadOnlyList<MatchConclusion> AcrossMatches(MatchRecord latest, IEnumerable<MatchRecord> history)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(history);
        var others = history.Where(record => record.Id != latest.Id && record.GameId == latest.GameId
            && record.OverWifi == latest.OverWifi).ToArray();
        return [.. latest.Analysis.Conclusions.Select(conclusion =>
            conclusion.Settle == MatchSettle.MoreMatches
            && 1 + others.Count(record => record.Analysis.Conclusions.Any(other => other.Cause == conclusion.Cause
                && other.Figures.Program == conclusion.Figures.Program)) >= MatchesForRareEvents
                ? conclusion with { Certainty = MatchCertainty.Likely, Settle = MatchSettle.CompareOnOff }
                : conclusion)];
    }

    private static MatchConclusion Conclusion(MatchCause cause, NetworkSegment segment, MatchCertainty certainty,
        MatchFigures figures, MatchSettle settle, bool overWifi)
    {
        var control = segment is NetworkSegment.LocalNicDriver or NetworkSegment.Lan or NetworkSegment.HostDriver
            ? LocalControl.RequiresChoice : LocalControl.None;
        return new(cause, segment, certainty, ResponsibilityAssigner.Assign(segment, control), figures, settle, overWifi);
    }

    /// <summary>One probed address, or null when it answered too little to say anything.</summary>
    private sealed record ProbedPath(ProbeStatistics Statistics, double SpikeAboveMs, Func<MatchTick, double?> Read)
    {
        public static ProbedPath? From(IReadOnlyList<MatchTick> ticks, Func<MatchTick, double?> read, bool probed, GameProfile profile)
        {
            if (!probed || ticks.Count == 0) return null;
            var statistics = ProbeStatistics.Calculate("match", "match",
                [.. ticks.Select(tick => new ProbeSample(tick.At, read(tick)))]);
            // Under half answered is an address that limits or ignores ICMP, not a line losing packets.
            if (statistics.Received * 2 < statistics.Sent) return null;
            return new(statistics, statistics.MedianMs!.Value + Math.Max(15, profile.PlayableJitterMs), read);
        }

        public bool Bad(MatchTick tick) => Read(tick) is not { } value || value > SpikeAboveMs;

        public MatchPathStats Stats() => new(Statistics.Sent, Statistics.Received, Statistics.MedianMs,
            Statistics.P95Ms, Statistics.JitterMs, Statistics.LossPercent);
    }

    private static List<Trouble> Locate(MatchEvidence evidence, ProbedPath? gateway, ProbedPath? hop, ProbedPath? server)
    {
        var ticks = evidence.Ticks;
        var gapped = new bool[ticks.Count];
        foreach (var gap in evidence.FlowGaps ?? [])
        {
            if (gap.GapMs < Math.Max(50, GapTicks * evidence.Target.Game.Profile.TickIntervalMs)) continue;
            if (Nearest(ticks, gap.At) is { } index) gapped[index] = true;
        }

        // A trace that failed part way saw only part of the match, so the pings still count then.
        var packets = evidence.FlowGaps is not null && evidence.TraceError is null
            && string.Equals(evidence.Target.Game.Protocol, "UDP", StringComparison.OrdinalIgnoreCase);
        bool GameBad(int index) => gapped[index] || !packets && server?.Bad(ticks[index]) == true;
        bool Around(int index, Func<int, bool> test) =>
            test(index)
            || index > 0 && ticks[index].At - ticks[index - 1].At <= Alignment && test(index - 1)
            || index + 1 < ticks.Count && ticks[index + 1].At - ticks[index].At <= Alignment && test(index + 1);

        var troubles = new List<Trouble>();
        for (var index = 0; index < ticks.Count; index++)
        {
            var tick = ticks[index];
            var atGateway = gateway?.Bad(tick) == true;
            if (atGateway)
            {
                // A router may simply answer its own pings late. It counts as confirmed only when
                // something passing through it suffered at the same moment.
                var confirmed = Around(index, at => GameBad(at) || hop?.Bad(ticks[at]) == true);
                troubles.Add(new(index, tick.At, Place.Local, confirmed));
            }
            // A hop that is slow while the game is fine is only deprioritising the probe: not trouble.
            else if (GameBad(index))
            {
                // Trouble already placed at the router one second either side is the same event.
                if (gateway is not null && Around(index, at => gateway.Bad(ticks[at]))) continue;
                var place = gateway is null ? Place.Unlocated
                    : hop is null ? Place.Beyond
                    : Around(index, at => hop.Bad(ticks[at])) ? Place.Access
                    : Place.Game;
                troubles.Add(new(index, tick.At, place, gapped[index]));
            }
        }

        // A hop that often answers late is slow at some troubled seconds by accident. It takes more
        // than that to blame the line.
        var access = troubles.Count(trouble => trouble.Place == Place.Access);
        if (access > 0)
        {
            var slow = Enumerable.Range(0, ticks.Count).Count(index => Around(index, at => hop!.Bad(ticks[at])));
            var outward = troubles.Count(trouble => trouble.Place is Place.Access or Place.Game);
            if (AtLeast(access, outward, (double)slow / ticks.Count) > Chance)
                troubles = [.. troubles.Select(trouble => trouble.Place == Place.Access ? trouble with { Place = Place.Game } : trouble)];
        }

        return troubles;
    }

    /// <summary>The probability of at least <paramref name="hits"/> of <paramref name="tries"/> falling on a slow second by chance.</summary>
    private static double AtLeast(int hits, int tries, double share)
    {
        if (share >= 1) return 1;
        var term = tries * Math.Log(1 - share);
        var below = 0d;
        for (var i = 0; i < hits; i++)
        {
            below += Math.Exp(term);
            term += Math.Log((double)(tries - i) / (i + 1) * share / (1 - share));
        }

        return Math.Max(0, 1 - below);
    }

    private static int? Nearest(IReadOnlyList<MatchTick> ticks, DateTimeOffset at)
    {
        var low = 0;
        var high = ticks.Count - 1;
        if (high < 0) return null;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ticks[middle].At < at) low = middle + 1;
            else high = middle;
        }

        if (low > 0 && at - ticks[low - 1].At < (ticks[low].At - at).Duration()) low--;
        return (ticks[low].At - at).Duration() <= Alignment ? low : null;
    }

    private static MatchConclusion AtPlace(MatchEvidence evidence, Place place, IReadOnlyList<Trouble> troubles,
        ProbedPath? gateway, ProbedPath? hop, ProbedPath? server, double minutes)
    {
        var path = place switch
        {
            Place.Local => gateway,
            Place.Access => hop,
            _ => server
        };
        // The hop is judged a second either side of the trouble, so its worst reply is read there too.
        var reach = place == Place.Access ? 1 : 0;
        var replies = path is null ? [] : troubles
            .SelectMany(trouble => Enumerable.Range(trouble.Index - reach, 2 * reach + 1))
            .Where(index => index >= 0 && index < evidence.Ticks.Count)
            .Select(index => path.Read(evidence.Ticks[index])).OfType<double>().ToArray();
        var confirmed = troubles.Count(trouble => trouble.Confirmed);
        var figures = new MatchFigures(minutes, troubles.Count, confirmed,
            path?.Statistics.MedianMs, replies.Length == 0 ? null : replies.Max());
        var overWifi = evidence.Target.OverWifi;
        var rare = troubles.Count < MinimumEvents;

        MatchConclusion Result(MatchCause cause, NetworkSegment segment, MatchCertainty certainty, MatchSettle settle) =>
            Conclusion(cause, segment, rare ? MatchCertainty.NotKnown : certainty, figures,
                rare ? MatchSettle.MoreMatches : settle, overWifi);

        switch (place)
        {
            case Place.Local:
                figures = figures with
                {
                    WifiDrops = evidence.WifiEvents?.Count(item => item.Kind == WifiLinkEventKind.Disconnected) ?? 0,
                    WifiRoams = evidence.WifiEvents?.Count(item => item.Kind == WifiLinkEventKind.Roamed) ?? 0,
                    Driver = BusyDriver(evidence, troubles),
                    SignalDbm = Signal(evidence, troubles)
                };
                var segment = overWifi ? NetworkSegment.Lan : NetworkSegment.LocalNicDriver;
                if (overWifi && Period(troubles) is { } period)
                {
                    figures = figures with { PeriodSeconds = period };
                    return Result(MatchCause.WifiPeriodic, segment, MatchCertainty.Likely, MatchSettle.CompareOnOff);
                }

                var proven = confirmed >= MinimumEvents && confirmed * 2 >= troubles.Count;
                return Result(MatchCause.LocalLink, segment, proven ? MatchCertainty.Proven : MatchCertainty.Likely,
                    proven ? MatchSettle.Nothing : MatchSettle.CompareOnOff);

            case Place.Access:
                // Proven needs a hop that otherwise always answers: a patchy one could be faking the delay.
                var reliable = hop!.Statistics.LossPercent <= 10;
                return Result(MatchCause.AccessLine, NetworkSegment.IspAccess,
                    reliable ? MatchCertainty.Proven : MatchCertainty.Likely,
                    reliable ? MatchSettle.Nothing : MatchSettle.OtherTimes);

            case Place.Game:
                return Result(MatchCause.RouteOrServer, NetworkSegment.RemoteEndpoint, MatchCertainty.Likely, MatchSettle.OtherTimes);

            case Place.Beyond:
                return Result(MatchCause.BeyondRouter, NetworkSegment.ExternalHop, MatchCertainty.NotKnown, MatchSettle.HopThatAnswers);

            default:
                return Result(MatchCause.Unlocated, NetworkSegment.Unknown, MatchCertainty.NotKnown, MatchSettle.RouterThatAnswers);
        }
    }

    private static int? Signal(MatchEvidence evidence, IReadOnlyList<Trouble> troubles)
    {
        int[] readings = [.. troubles.Select(trouble => evidence.Ticks[trouble.Index].SignalDbm).OfType<int>().Order()];
        return readings.Length == 0 ? null : readings[readings.Length / 2];
    }

    /// <summary>
    /// The interval the trouble repeats at, or null. Needs four separate events with most intervals
    /// close to the middle one.
    /// </summary>
    private static double? Period(IReadOnlyList<Trouble> troubles)
    {
        var starts = new List<DateTimeOffset>();
        DateTimeOffset? previous = null;
        foreach (var trouble in troubles)
        {
            if (previous is not { } last || trouble.At - last > TimeSpan.FromSeconds(2.5)) starts.Add(trouble.At);
            previous = trouble.At;
        }

        if (starts.Count < 4) return null;
        var intervals = starts.Zip(starts.Skip(1), (a, b) => (b - a).TotalSeconds).Order().ToArray();
        var median = ProbeStatistics.Percentile(intervals, 0.5)!.Value;
        var close = intervals.Count(interval => Math.Abs(interval - median) <= Math.Max(1.5, median * 0.1));
        return median >= 5 && close * 10 >= intervals.Length * 7 ? median : null;
    }

    /// <summary>Each process's megabits per second at each tick, without the game and SockTuner itself.</summary>
    private static Dictionary<string, Dictionary<int, double>> Heavy(MatchEvidence evidence)
    {
        var busy = new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase);
        foreach (var second in evidence.Traffic ?? [])
        {
            if (Nearest(evidence.Ticks, second.At) is not { } index) continue;
            foreach (var app in AppTrafficSample.ByApp(second.Apps.Where(app => app.ProcessId != evidence.Target.ProcessId)))
            {
                if (string.Equals(app.Name, evidence.Target.ProcessName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(app.Name, "SockTuner", StringComparison.OrdinalIgnoreCase)) continue;
                var mbps = app.DownloadMbps + app.UploadMbps;
                if (mbps < HeavyMbps) continue;
                if (!busy.TryGetValue(app.Name, out var at)) busy[app.Name] = at = [];
                at[index] = mbps;
            }
        }

        return busy;
    }

    /// <summary>
    /// The one program whose transfers go with the trouble. Trouble has to be far more frequent while
    /// it transfers than while it does not: a program busy all match long explains nothing.
    /// </summary>
    private static MatchConclusion? Program(MatchEvidence evidence, IReadOnlyList<Trouble> troubles, double minutes)
    {
        if (troubles.Count == 0) return null;
        var best = Heavy(evidence)
            .Select(pair =>
            {
                bool While(Trouble trouble) => pair.Value.ContainsKey(trouble.Index)
                    || pair.Value.ContainsKey(trouble.Index - 1) || pair.Value.ContainsKey(trouble.Index + 1);
                var during = troubles.Where(While).ToArray();
                var busyShare = (double)pair.Value.Count / evidence.Ticks.Count;
                var rateBusy = (double)during.Length / pair.Value.Count;
                var rateIdle = (double)(troubles.Count - during.Length) / Math.Max(1, evidence.Ticks.Count - pair.Value.Count);
                return (Name: pair.Key, During: during, Mbps: pair.Value.Values.Average(), busyShare, rateBusy, rateIdle);
            })
            .Where(item => item.During.Length * 10 >= troubles.Count * 7 && item.busyShare <= 0.5 && item.rateBusy >= 3 * item.rateIdle)
            .OrderByDescending(item => item.During.Length)
            .FirstOrDefault();
        if (best.During is null) return null;

        var rare = best.During.Length < MinimumEvents;
        return Conclusion(MatchCause.BackgroundProgram, NetworkSegment.HostDriver,
            rare ? MatchCertainty.NotKnown : MatchCertainty.Likely,
            new MatchFigures(minutes, best.During.Length, best.During.Count(trouble => trouble.Confirmed),
                Program: best.Name, ProgramMbps: best.Mbps),
            rare ? MatchSettle.MoreMatches : MatchSettle.PauseTheProgram, evidence.Target.OverWifi);
    }

    /// <summary>What the server ping gained while another program transferred; null without both sides.</summary>
    private static double? UnderLoad(MatchEvidence evidence)
    {
        var busy = Heavy(evidence).Values.SelectMany(at => at.Keys).ToHashSet();
        double[] loaded = [.. busy.Select(index => evidence.Ticks[index].ServerMs).OfType<double>().Order()];
        double[] idle = [.. evidence.Ticks.Where((_, index) => !busy.Contains(index)).Select(tick => tick.ServerMs).OfType<double>().Order()];
        if (loaded.Length < 10 || idle.Length < 10) return null;
        var rise = ProbeStatistics.Percentile(loaded, 0.5)!.Value - ProbeStatistics.Percentile(idle, 0.5)!.Value;
        return rise > 0 ? rise : null;
    }

    /// <summary>The driver with the most interrupt time in the watched seconds where the trouble fell, if it stood out there.</summary>
    private static string? BusyDriver(MatchEvidence evidence, IReadOnlyList<Trouble> troubles)
    {
        var windows = evidence.DriverWindows;
        if (windows is null || windows.Count == 0) return null;
        bool Hit(DpcIsrWindow window) => troubles.Any(trouble => trouble.At >= window.StartedAt && trouble.At < window.EndedAt);
        static double Busiest(DpcIsrWindow window) => window.Drivers.Count == 0 ? 0 : window.Drivers.Max(driver => driver.TotalElapsedMs);

        var during = windows.Where(Hit).ToArray();
        var quiet = windows.Where(window => !Hit(window)).ToArray();
        if (during.Length < MinimumEvents || quiet.Length == 0) return null;
        if (during.Average(Busiest) < 2 * quiet.Average(Busiest)) return null;
        return during.SelectMany(window => window.Drivers).GroupBy(driver => driver.DriverName)
            .OrderByDescending(group => group.Sum(driver => driver.TotalElapsedMs)).FirstOrDefault()?.Key;
    }
}
